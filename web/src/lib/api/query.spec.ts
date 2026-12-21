import { QueryClient, QueryObserver } from '@tanstack/svelte-query';
import { describe, expect, it } from 'vitest';
import { EventSafeQueryClient } from './query.ts';

/** A server whose answers the test hands out one by one. */
function server() {
	const pending: ((value: string) => void)[] = [];
	return {
		calls: () => pending.length,
		fetch: () => new Promise<string>((resolve) => pending.push(resolve)),
		answer: (index: number, value: string) => pending[index](value)
	};
}

/** An observed query (as on a page) whose first fetch is running; resolves with the observed data. */
function observe(client: QueryClient, fetch: () => Promise<string>) {
	const observer = new QueryObserver(client, { queryKey: ['run'], queryFn: fetch, retry: false });
	const seen: (string | undefined)[] = [];
	const stop = observer.subscribe((result) => seen.push(result.data));
	return { observer, seen, stop };
}

async function settle() {
	for (let i = 0; i < 5; i++) await new Promise((resolve) => setTimeout(resolve, 0));
}

describe('EventSafeQueryClient', () => {
	it('fetches again when invalidated while the first fetch runs', async () => {
		const client = new EventSafeQueryClient();
		const api = server();
		const { observer, stop } = observe(client, api.fetch);
		await settle();
		expect(api.calls()).toBe(1);

		// An event: the run changed after the server read it for the first fetch.
		void client.invalidateQueries({ queryKey: ['run'] });
		api.answer(0, 'Running');
		await settle();
		expect(api.calls()).toBe(2);
		api.answer(1, 'WaitingForInput');
		await settle();
		expect(observer.getCurrentResult().data).toBe('WaitingForInput');
		stop();
	});

	it('only marks the query when asked for no refetch', async () => {
		const client = new EventSafeQueryClient();
		const api = server();
		const { stop } = observe(client, api.fetch);
		await settle();
		void client.invalidateQueries({ queryKey: ['run'], refetchType: 'none' });
		api.answer(0, 'Running');
		await settle();
		expect(api.calls()).toBe(1);
		expect(client.getQueryState(['run'])?.isInvalidated).toBe(true);
		stop();
	});

	it('restarts a fetch of a query that has data, like TanStack Query', async () => {
		const client = new EventSafeQueryClient();
		const api = server();
		const { observer, stop } = observe(client, api.fetch);
		await settle();
		api.answer(0, 'Queued');
		await settle();
		void observer.refetch();
		await settle();
		void client.invalidateQueries({ queryKey: ['run'] });
		await settle();
		expect(api.calls()).toBe(3);
		api.answer(2, 'Running');
		await settle();
		expect(observer.getCurrentResult().data).toBe('Running');
		stop();
	});

	it('is needed: a plain QueryClient keeps the first answer', async () => {
		const client = new QueryClient();
		const api = server();
		const { observer, stop } = observe(client, api.fetch);
		await settle();
		void client.invalidateQueries({ queryKey: ['run'] });
		api.answer(0, 'Running');
		await settle();
		expect(api.calls()).toBe(1);
		expect(observer.getCurrentResult().data).toBe('Running');
		stop();
	});
});
