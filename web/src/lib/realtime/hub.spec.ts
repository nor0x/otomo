import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RealtimeHub, retryDelay, type HubConnectionLike, type HubEvent } from './hub.svelte.ts';

class FakeConnection implements HubConnectionLike {
	startResults: Array<'ok' | 'fail'> = [];
	invocations: Array<{ method: string; topics: string[] }> = [];
	#event?: (event: HubEvent) => void;
	#reconnecting?: () => void;
	#reconnected?: () => void;

	start() {
		return this.startResults.shift() === 'fail'
			? Promise.reject(new Error('refused'))
			: Promise.resolve();
	}
	stop() {
		return Promise.resolve();
	}
	on(_method: string, handler: (event: HubEvent) => void) {
		this.#event = handler;
	}
	invoke<T>(method: string, ...args: unknown[]) {
		this.invocations.push({ method, topics: args[0] as string[] });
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
});
