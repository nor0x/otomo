import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { HomeData, HomeScope } from '#lib/api/home.ts';
import type { HubEvent } from '#lib/realtime/hub.svelte.ts';
import { HomeDataClient, groupOf, refetchInterval } from './data.svelte.ts';

type Handler = (event: HubEvent) => void;

function fakeHub() {
	const handlers = new Map<string, Handler>();
	let resynced: () => void = () => {};
	return {
		on: <T>(type: string, handler: (event: HubEvent<T>) => void) => {
			handlers.set(type, handler as Handler);
			return () => void handlers.delete(type);
		},
		onResynced: (handler: () => void) => {
			resynced = handler;
			return () => {};
		},
		emit: (type: string, data: unknown = {}) =>
			handlers.get(type)?.({ id: '1', ts: '', topic: '', type, data }),
		resync: () => resynced()
	};
}

const agent = {
	id: 'a1',
	slug: 'ada',
	name: 'Ada',
	description: '',
	status: 'Idle',
	group: 'around',
	activity: null,
	activitySince: null,
	lastActiveAt: null,
	avatarSeed: 's',
	pending: 0,
	delegatingTo: [],
	hasComputer: false,
	screen: 'none',
	stats: { threads: 0, runsToday: 0, tokensToday: 0, costToday: 0 }
};

function result(scopes: readonly HomeScope[]): HomeData {
	const data: Record<string, unknown> = {};
	for (const scope of scopes)
		data[scope] = scope === 'agents' ? [{ ...agent }] : { count: 1, items: [] };
	return data as unknown as HomeData;
}

describe('home data', () => {
	beforeEach(() => vi.useFakeTimers());
	afterEach(() => vi.useRealTimers());

	it('loads only the scopes in use, once each', async () => {
		const fetcher = vi.fn((scopes: readonly HomeScope[]) => Promise.resolve(result(scopes)));
		const client = new HomeDataClient(fakeHub(), fetcher);
		const release = client.use(['agents', 'inbox']);
		client.use(['agents']);
		await vi.runAllTimersAsync();
		expect(fetcher.mock.calls).toEqual([[['agents', 'inbox']]]);
		expect(client.data.agents?.[0].name).toBe('Ada');
		expect(client.data.threads).toBeNull();
		release();
		release();
	});

	it('applies agent.status in place and refetches touched scopes at most every 2 s', async () => {
		const hub = fakeHub();
		const fetcher = vi.fn((scopes: readonly HomeScope[]) => Promise.resolve(result(scopes)));
		const client = new HomeDataClient(hub, fetcher);
		client.use(['agents', 'inbox']);
		await vi.runAllTimersAsync();

		hub.emit('agent.status', {
			agentId: 'a1',
			status: 'Running',
			activeRunCount: 1,
			pendingInputCount: 0,
			currentActivity: 'Reading'
		});
		expect(client.data.agents?.[0]).toMatchObject({
			status: 'Running',
			group: 'working',
			activity: 'Reading'
		});

		fetcher.mockClear();
		hub.emit('inputRequest.created');
		hub.emit('inputRequest.created');
		hub.emit('job.run'); // jobs are not in use
		await vi.advanceTimersByTimeAsync(refetchInterval);
		expect(fetcher.mock.calls).toEqual([[['inbox', 'agents']]]);

		hub.resync();
		await vi.advanceTimersByTimeAsync(refetchInterval);
		expect(fetcher).toHaveBeenCalledTimes(2);
	});

	it('reports a failed first load per scope', async () => {
		const client = new HomeDataClient(fakeHub(), () => Promise.reject(new Error('offline')));
		client.use(['usage']);
		await vi.runAllTimersAsync();
		expect(client.errors.usage).toBe('offline');
	});

	it('groups agents like the room', () => {
		expect(groupOf('Idle', 1, 0)).toBe('needsYou');
		expect(groupOf('Disabled', 0, 0)).toBe('resting');
		expect(groupOf('Error', 0, 0)).toBe('needsYou');
		expect(groupOf('Idle', 0, 2)).toBe('working');
		expect(groupOf('Idle', 0, 0)).toBe('around');
	});
});
