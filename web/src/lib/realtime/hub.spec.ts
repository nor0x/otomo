import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
	RealtimeHub,
	resumeCheckAfterMs,
	resumeCheckTimeoutMs,
	retryDelay,
	type HubConnectionLike,
	type HubEvent
} from './hub.svelte.ts';

class FakeConnection implements HubConnectionLike {
	startResults: Array<'ok' | 'fail'> = [];
	invocations: Array<{ method: string; topics: string[] }> = [];
	/** A dead socket the client still believes in: calls never answer. */
	hang = false;
	stopped = 0;
	#event?: (event: HubEvent) => void;
	#reconnecting?: () => void;
	#reconnected?: () => void;

	start() {
		return this.startResults.shift() === 'fail'
			? Promise.reject(new Error('refused'))
			: Promise.resolve();
	}
	stop() {
		this.stopped++;
		return Promise.resolve();
	}
	on(_method: string, handler: (event: HubEvent) => void) {
		this.#event = handler;
	}
	invoke<T>(method: string, ...args: unknown[]) {
		this.invocations.push({ method, topics: args[0] as string[] });
		if (this.hang) return new Promise<T>(() => {});
		return Promise.resolve({ accepted: args[0], rejected: [] } as T);
	}
	onreconnecting(callback: () => void) {
		this.#reconnecting = callback;
	}
	onreconnected(callback: () => void) {
		this.#reconnected = callback;
	}
	onclose() {}

	push(event: Partial<HubEvent>) {
		this.#event?.({ id: '1', ts: '', topic: 'workspace', data: {}, type: 'x', ...event });
	}
	dropAndRecover() {
		this.#reconnecting?.();
		this.#reconnected?.();
	}
	drop() {
		this.#reconnecting?.();
	}
}

describe('RealtimeHub', () => {
	let fake: FakeConnection;
	let hub: RealtimeHub;

	beforeEach(() => {
		vi.useFakeTimers();
		fake = new FakeConnection();
		hub = new RealtimeHub(() => fake);
	});
	afterEach(() => {
		vi.useRealTimers();
	});

	it('is offline until connected, then connected', async () => {
		expect(hub.status).toBe('offline');
		await hub.start();
		expect(hub.status).toBe('connected');
		await hub.stop();
		expect(hub.status).toBe('offline');
	});

	it('sends presence when connected and again after a reconnect', async () => {
		hub.setPresence('t1');
		expect(fake.invocations).toEqual([]);
		await hub.start();
		expect(fake.invocations.filter((i) => i.method === 'SetPresence')).toHaveLength(1);
		fake.dropAndRecover();
		await vi.advanceTimersByTimeAsync(0);
		const presence = fake.invocations.filter((i) => i.method === 'SetPresence');
		expect(presence.map((i) => i.topics)).toEqual(['t1', 't1']);
		hub.setPresence(null);
		expect(fake.invocations.at(-1)).toEqual({ method: 'SetPresence', topics: null });
	});

	it('retries a failed start with backoff and reports reconnecting', async () => {
		fake.startResults = ['fail', 'fail', 'ok'];
		await hub.start();
		expect(hub.status).toBe('offline');
		await vi.advanceTimersByTimeAsync(retryDelay(1));
		expect(hub.status).toBe('reconnecting');
		await vi.advanceTimersByTimeAsync(retryDelay(2));
		expect(hub.status).toBe('connected');
	});

	it('ref-counts topics and only talks to the server on the first and last use', async () => {
		await hub.start();
		const a = hub.subscribe(['thread:1']);
		const b = hub.subscribe(['thread:1', 'run:2']);
		await vi.runAllTimersAsync();
		expect(fake.invocations).toEqual([
			{ method: 'Subscribe', topics: ['thread:1'] },
			{ method: 'Subscribe', topics: ['run:2'] }
		]);

		a();
		a();
		expect(fake.invocations).toHaveLength(2);
		b();
		expect(fake.invocations.at(-1)).toEqual({
			method: 'Unsubscribe',
			topics: ['thread:1', 'run:2']
		});
		expect(hub.topics).toEqual([]);
	});

	it('subscribes topics added before connecting once connected', async () => {
		hub.subscribe(['agent:7']);
		await hub.start();
		expect(fake.invocations).toEqual([{ method: 'Subscribe', topics: ['agent:7'] }]);
	});

	it('tells a subscriber when its topics are confirmed after the first connect', async () => {
		const subscribed = vi.fn();
		hub.subscribe(['knowledge:1'], subscribed);
		expect(subscribed).not.toHaveBeenCalled();
		await hub.start();
		expect(subscribed).toHaveBeenCalledTimes(1);
	});

	it('tells a subscriber once the server answered its Subscribe, not before', async () => {
		await hub.start();
		fake.hang = true;
		const subscribed = vi.fn();
		hub.subscribe(['knowledge:1', 'run:2'], subscribed);
		await vi.runAllTimersAsync();
		expect(subscribed).not.toHaveBeenCalled();

		fake.hang = false;
		const second = vi.fn();
		hub.subscribe(['run:3'], second);
		await vi.runAllTimersAsync();
		expect(second).toHaveBeenCalledTimes(1);
		expect(subscribed).not.toHaveBeenCalled();
	});

	it('does not call back for topics already confirmed, or after unsubscribing', async () => {
		await hub.start();
		hub.subscribe(['thread:1']);
		await vi.runAllTimersAsync();
		const again = vi.fn();
		hub.subscribe(['thread:1'], again);
		await vi.runAllTimersAsync();
		expect(again).not.toHaveBeenCalled();

		fake.hang = true;
		const gone = vi.fn();
		const off = hub.subscribe(['thread:2'], gone);
		off();
		fake.hang = false;
		fake.dropAndRecover();
		await vi.runAllTimersAsync();
		expect(gone).not.toHaveBeenCalled();
	});

	it('waits for the resubscribe of a topic subscribed while reconnecting', async () => {
		await hub.start();
		hub.subscribe(['thread:1']);
		await vi.runAllTimersAsync();
		fake.drop();
		const subscribed = vi.fn();
		hub.subscribe(['thread:1'], subscribed);
		await vi.runAllTimersAsync();
		expect(subscribed).not.toHaveBeenCalled();
		fake.dropAndRecover();
		await vi.runAllTimersAsync();
		expect(subscribed).toHaveBeenCalledTimes(1);
	});

	it('dispatches events by type and to wildcard handlers', async () => {
		await hub.start();
		const typed = vi.fn();
		const all = vi.fn();
		const off = hub.on('agent.status', typed);
		hub.on('*', all);

		fake.push({ type: 'agent.status', data: { status: 'Running' } });
		fake.push({ type: 'other' });
		expect(typed).toHaveBeenCalledOnce();
		expect(typed.mock.calls[0][0]).toMatchObject({ data: { status: 'Running' } });
		expect(all).toHaveBeenCalledTimes(2);

		off();
		fake.push({ type: 'agent.status' });
		expect(typed).toHaveBeenCalledOnce();
	});

	it('resubscribes and signals resynced after a reconnect', async () => {
		await hub.start();
		hub.subscribe(['thread:1']);
		const resynced = vi.fn();
		hub.onResynced(resynced);

		fake.drop();
		expect(hub.status).toBe('reconnecting');
		fake.dropAndRecover();
		await vi.runAllTimersAsync();

		expect(hub.status).toBe('connected');
		expect(fake.invocations.at(-1)).toEqual({ method: 'Subscribe', topics: ['thread:1'] });
		expect(resynced).toHaveBeenCalledOnce();
	});

	describe('resume (spec 21 §6.4, D44)', () => {
		let made: FakeConnection[];

		beforeEach(() => {
			made = [];
			hub = new RealtimeHub(() => {
				const connection = new FakeConnection();
				made.push(connection);
				return connection;
			});
		});

		const presence = (connection: FakeConnection) =>
			connection.invocations.filter((i) => i.method === 'SetPresence').map((i) => i.topics);

		it('does nothing after a short absence with the connection up', async () => {
			await hub.start();
			await hub.resume(resumeCheckAfterMs - 1);
			expect(made).toHaveLength(1);
			expect(made[0].invocations).toEqual([]);
		});

		it('checks the connection after a long absence and keeps it when it answers', async () => {
			await hub.start();
			const resynced = vi.fn();
			hub.onResynced(resynced);
			await hub.resume(10 * 60_000);
			expect(made).toHaveLength(1);
			expect(presence(made[0])).toEqual([null]);
			expect(resynced).not.toHaveBeenCalled();
		});

		it('replaces a connection that does not answer, resyncs and ignores the old one', async () => {
			hub.setPresence('t1');
			await hub.start();
			hub.subscribe(['thread:1']);
			await vi.runAllTimersAsync();
			const resynced = vi.fn();
			hub.onResynced(resynced);
			const events = vi.fn();
			hub.on('*', events);
			made[0].hang = true;

			const resuming = hub.resume(10 * 60_000);
			await vi.advanceTimersByTimeAsync(resumeCheckTimeoutMs);
			await resuming;

			expect(made).toHaveLength(2);
			expect(made[0].stopped).toBe(1);
			expect(hub.status).toBe('connected');
			expect(made[1].invocations).toEqual([
				{ method: 'Subscribe', topics: ['thread:1'] },
				{ method: 'SetPresence', topics: 't1' }
			]);
			expect(resynced).toHaveBeenCalledOnce();

			made[0].push({ type: 'late' });
			made[0].dropAndRecover();
			expect(events).not.toHaveBeenCalled();
			made[1].push({ type: 'fresh' });
			expect(events).toHaveBeenCalledOnce();
			expect(resynced).toHaveBeenCalledOnce();
		});

		it('reconnects at once instead of waiting for the next retry', async () => {
			await hub.start();
			made[0].drop();
			expect(hub.status).toBe('reconnecting');
			const resynced = vi.fn();
			hub.onResynced(resynced);

			await hub.resume(0);

			expect(made).toHaveLength(2);
			expect(hub.status).toBe('connected');
			expect(resynced).toHaveBeenCalledOnce();
		});

		it('replaces a connection whose own retry waits 30 s', async () => {
			let first = true;
			hub = new RealtimeHub(() => {
				const connection = new FakeConnection();
				if (first) connection.startResults = ['fail', 'fail', 'fail', 'fail', 'fail', 'fail'];
				first = false;
				made.push(connection);
				return connection;
			});
			await hub.start();
			await vi.advanceTimersByTimeAsync(20_000);
			expect(hub.status).toBe('reconnecting');

			await hub.resume(0);

			expect(hub.status).toBe('connected');
			await vi.advanceTimersByTimeAsync(60_000);
			expect(made).toHaveLength(2);
		});

		it('runs one resume at a time', async () => {
			await hub.start();
			made[0].hang = true;
			const a = hub.resume(10 * 60_000);
			const b = hub.resume(10 * 60_000);
			expect(b).toBe(a);
			await vi.advanceTimersByTimeAsync(resumeCheckTimeoutMs);
			await a;
			expect(made).toHaveLength(2);
		});

		it('does nothing once stopped', async () => {
			await hub.start();
			await hub.stop();
			await hub.resume(10 * 60_000);
			expect(made).toHaveLength(1);
			expect(hub.status).toBe('offline');
		});

		it('tells the server no presence while the page is hidden', async () => {
			hub.setPresence('t1');
			await hub.start();
			hub.setVisible(false);
			hub.setVisible(false);
			hub.setPresence('t2');
			hub.setVisible(true);
			expect(presence(made[0])).toEqual(['t1', null, null, 't2']);
		});

		it('sends no presence after a reconnect while hidden', async () => {
			hub.setPresence('t1');
			await hub.start();
			hub.setVisible(false);
			made[0].dropAndRecover();
			await vi.runAllTimersAsync();
			expect(presence(made[0])).toEqual(['t1', null]);
		});
	});
});
