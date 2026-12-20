import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type {
	AssistantMessagePayload,
	EntriesPage,
	EntryDto,
	Run,
	ThreadDetail
} from '#lib/api/threads.ts';
import type { HubEvent } from '#lib/realtime/hub.svelte.ts';
import { ThreadStore, type ThreadHub } from './thread.svelte.ts';

const threadId = 't1';

class FakeHub implements ThreadHub {
	topics: string[] = [];
	#handlers = new Map<string, Set<(event: HubEvent) => void>>();
	#resynced = new Set<() => void>();
	#subscribed: (() => void)[] = [];

	subscribe(topics: string[], onSubscribed?: () => void) {
		this.topics.push(...topics);
		if (onSubscribed) this.#subscribed.push(onSubscribed);
		return () => {
			this.topics = this.topics.filter((t) => !topics.includes(t));
		};
	}
	on<T>(type: string, handler: (event: HubEvent<T>) => void) {
		let set = this.#handlers.get(type);
		if (!set) this.#handlers.set(type, (set = new Set()));
		set.add(handler as (event: HubEvent) => void);
		return () => set.delete(handler as (event: HubEvent) => void);
	}
	onResynced(handler: () => void) {
		this.#resynced.add(handler);
		return () => this.#resynced.delete(handler);
	}
	emit(type: string, data: object, ts = '2026-01-01T00:00:10Z') {
		const event: HubEvent = {
			id: crypto.randomUUID(),
			type,
			ts,
			topic: `thread:${threadId}`,
			data
		};
		for (const handler of this.#handlers.get(type) ?? []) handler(event);
	}
	resync() {
		for (const handler of this.#resynced) handler();
	}
	/** The server confirmed the subscriptions. */
	confirm() {
		for (const handler of this.#subscribed.splice(0)) handler();
	}
}

function entry(
	seq: number,
	type: string,
	payload: object,
	state: 'Sealed' | 'Streaming' = 'Sealed'
): EntryDto {
	return {
		id: `e${seq}`,
		seq,
		type,
		state,
		runId: 'r1',
		createdAt: `2026-01-01T00:00:0${seq % 10}Z`,
		payload
	};
}

const user = (seq: number, text: string) =>
	entry(seq, 'user.message', { text, attachments: [], submittedBy: 'User' });

const assistant = (
	seq: number,
	text: string,
	state: 'Sealed' | 'Streaming' = 'Sealed',
	toolCalls: { toolCallId: string; name: string; argumentsJson: string }[] = []
) =>
	entry(
		seq,
		'assistant.message',
		{
			text,
			reasoning: null,
			toolCalls,
			state: state === 'Sealed' ? 'Complete' : 'Streaming',
			model: { connectionId: 'c', modelId: 'm' },
			stepId: 's'
		},
		state
	);

const toolResult = (seq: number, toolCallId: string, status = 'Ok') =>
	entry(seq, 'tool.result', {
		toolCallId,
		status,
		content: [{ type: 'text', text: 'done' }],
		isTruncated: false
	});

function detail(overrides: Partial<ThreadDetail> = {}): ThreadDetail {
	return {
		id: threadId,
		agentId: 'a1',
		title: 'Chat',
		origin: 'User',
		pinned: false,
		lastEntryAt: null,
		activeRunId: null,
		archived: false,
		createdAt: '2026-01-01T00:00:00Z',
		activeRun: null,
		plan: null,
		...overrides
	};
}

function run(id: string, status: Run['status'] = 'Running', toolCalls: Run['toolCalls'] = []): Run {
	return {
		id,
		agentId: 'a1',
		agentVersionId: 'v1',
		threadId,
		origin: 'User',
		parentRunId: null,
		status,
		createdAt: '2026-01-01T00:00:00Z',
		startedAt: '2026-01-01T00:00:00Z',
		completedAt: null,
		errorCode: null,
		errorMessage: null,
		stepCount: 1,
		inputTokens: 0,
		outputTokens: 0,
		cachedInputTokens: 0,
		costMicroUsd: 0,
		steps: null,
		toolCalls
	};
}

/** A server: the full transcript, paged like `GET /entries`. */
class FakeApi {
	transcript: EntryDto[] = [];
	thread = detail();
	runs = new Map<string, Run>();
	entryCalls: { afterSeq?: number; beforeSeq?: number; limit?: number }[] = [];
	threadCalls = 0;

	getThread = () => {
		this.threadCalls++;
		return Promise.resolve(structuredClone(this.thread));
	};
	getEntries = (_id: string, q: { afterSeq?: number; beforeSeq?: number; limit?: number }) => {
		this.entryCalls.push(q);
		const limit = q.limit ?? 100;
		let items = this.transcript;
		let hasMore: boolean;
		if (q.afterSeq !== undefined) {
			items = items.filter((e) => e.seq > q.afterSeq!);
			hasMore = items.length > limit;
			items = items.slice(0, limit);
		} else {
			if (q.beforeSeq !== undefined) items = items.filter((e) => e.seq < q.beforeSeq!);
			hasMore = items.length > limit;
			items = items.slice(-limit);
		}
		return Promise.resolve<EntriesPage>(structuredClone({ items, hasMore }));
	};
	getRun = (id: string) => {
		const found = this.runs.get(id);
		return found ? Promise.resolve(structuredClone(found)) : Promise.reject(new Error('404'));
	};
}

const settle = () => vi.advanceTimersByTimeAsync(0);

describe('ThreadStore', () => {
	let hub: FakeHub;
	let server: FakeApi;
	let flushes: (() => void)[];

	function createStore() {
		return new ThreadStore(threadId, hub, {
			api: server,
			schedule: (flush) => flushes.push(flush),
			detailDelayMs: 0,
			now: () => new Date('2026-01-01T00:00:30Z')
		});
	}

	function runFlushes() {
		for (const flush of flushes.splice(0)) flush();
	}

	const textOf = (store: ThreadStore, seq: number) =>
		(store.entries.find((e) => e.seq === seq)?.payload as AssistantMessagePayload | undefined)
			?.text;

	beforeEach(() => {
		vi.useFakeTimers();
		hub = new FakeHub();
		server = new FakeApi();
		flushes = [];
	});
	afterEach(() => {
		vi.useRealTimers();
	});

	it('loads the latest page, the detail and subscribes to the thread topic', async () => {
		server.transcript = Array.from({ length: 150 }, (_, i) => user(i + 1, `m${i + 1}`));
		server.thread = detail({
			plan: { items: [{ text: 'step', status: 'InProgress' }], updatedAt: '' }
		});
		const store = createStore();
		await store.start();

		expect(hub.topics).toEqual([`thread:${threadId}`]);
		expect(store.loading).toBe(false);
		expect(store.entries).toHaveLength(100);
		expect(store.entries[0].seq).toBe(51);
		expect(store.hasOlder).toBe(true);
		expect(store.plan?.items[0].text).toBe('step');

		await store.loadOlder();
		expect(store.entries).toHaveLength(150);
		expect(store.entries[0].seq).toBe(1);
		expect(store.hasOlder).toBe(false);
		expect(server.entryCalls.at(-1)).toEqual({ beforeSeq: 51, limit: 100 });

		store.dispose();
		expect(hub.topics).toEqual([]);
	});

	it('streams text from deltas in batches and seals on entry.updated', async () => {
		server.transcript = [user(1, 'hi')];
		const store = createStore();
		await store.start();

		hub.emit('entry.appended', { threadId, seq: 2, entry: assistant(2, '', 'Streaming') });
		hub.emit('entry.delta', { threadId, seq: 2, text: 'Hel' });
		hub.emit('entry.delta', { threadId, seq: 2, text: 'lo' });
		expect(textOf(store, 2)).toBe(''); // not rendered before the scheduled flush
		expect(flushes).toHaveLength(1); // one flush for both deltas
		runFlushes();
		expect(textOf(store, 2)).toBe('Hello');

		hub.emit('entry.updated', { threadId, seq: 2, entry: assistant(2, 'Hello there') });
		expect(store.entries[1].state).toBe('Sealed');
		expect(textOf(store, 2)).toBe('Hello there');
	});

	it('creates a placeholder when a delta arrives before entry.appended and keeps the streamed text', async () => {
		server.transcript = [user(1, 'hi')];
		const store = createStore();
		await store.start();

		hub.emit('entry.delta', { threadId, seq: 2, reasoning: 'thinking ' });
		hub.emit('entry.delta', { threadId, seq: 2, text: 'Hi ' });
		runFlushes();
		expect(store.entries[1]).toMatchObject({ seq: 2, placeholder: true, state: 'Streaming' });
		expect(textOf(store, 2)).toBe('Hi ');

		// The appended event carries the payload from the first commit: behind what was streamed.
		hub.emit('entry.appended', { threadId, seq: 2, entry: assistant(2, '', 'Streaming') });
		expect(store.entries[1].placeholder).toBeUndefined();
		expect(store.entries[1].id).toBe('e2');
		expect(textOf(store, 2)).toBe('Hi ');
		expect((store.entries[1].payload as AssistantMessagePayload).reasoning).toBe('thinking ');

		hub.emit('entry.delta', { threadId, seq: 2, text: 'there' });
		runFlushes();
		expect(textOf(store, 2)).toBe('Hi there');
		expect(store.entries).toHaveLength(2);
	});

	it('ignores deltas and appends for sealed entries, and late deltas after the seal', async () => {
		server.transcript = [user(1, 'hi'), assistant(2, 'Final')];
		const store = createStore();
		await store.start();

		hub.emit('entry.delta', { threadId, seq: 2, text: ' extra' });
		hub.emit('entry.appended', { threadId, seq: 2, entry: assistant(2, '', 'Streaming') });
		runFlushes();
		expect(textOf(store, 2)).toBe('Final');
		expect(store.entries[1].state).toBe('Sealed');

		// A delta queued before the seal is dropped by the flush.
		hub.emit('entry.appended', { threadId, seq: 3, entry: assistant(3, '', 'Streaming') });
		hub.emit('entry.delta', { threadId, seq: 3, text: 'late' });
		hub.emit('entry.updated', { threadId, seq: 3, entry: assistant(3, 'sealed text') });
		runFlushes();
		expect(textOf(store, 3)).toBe('sealed text');
	});

	it('keeps streaming an entry while a steering message is appended after it', async () => {
		server.transcript = [user(1, 'hi')];
		const store = createStore();
		await store.start();

		hub.emit('entry.appended', { threadId, seq: 2, entry: assistant(2, '', 'Streaming') });
		hub.emit('entry.appended', { threadId, seq: 3, entry: user(3, 'steer') });
		hub.emit('entry.delta', { threadId, seq: 2, text: 'still going' });
		runFlushes();

		expect(store.entries.map((e) => e.seq)).toEqual([1, 2, 3]);
		expect(textOf(store, 2)).toBe('still going');
		expect(server.entryCalls).toHaveLength(1); // no gap fetch
	});

	it('fetches missing entries when entry.appended skips a sequence number', async () => {
		server.transcript = [user(1, 'hi')];
		const store = createStore();
		await store.start();

		server.transcript.push(assistant(2, 'missed'), user(3, 'next'));
		hub.emit('entry.appended', { threadId, seq: 3, entry: user(3, 'next') });
		await settle();

		expect(server.entryCalls.at(-1)).toEqual({ afterSeq: 1, limit: 100 });
		expect(store.entries.map((e) => e.seq)).toEqual([1, 2, 3]);
		expect(textOf(store, 2)).toBe('missed');
	});

	it('applies events that arrive while loading after the load, without duplicates', async () => {
		server.transcript = [user(1, 'hi'), assistant(2, '', 'Streaming')];
		let release!: () => void;
		const gate = new Promise<void>((r) => (release = r));
		const original = server.getEntries;
		server.getEntries = async (id, q) => {
			await gate;
			return original(id, q);
		};
		const store = createStore();
		const started = store.start();

		hub.emit('entry.appended', { threadId, seq: 2, entry: assistant(2, '', 'Streaming') });
		hub.emit('entry.delta', { threadId, seq: 2, text: 'abc' });
		hub.emit('entry.appended', { threadId, seq: 3, entry: user(3, 'more') });
		release();
		await started;
		runFlushes();

		expect(store.entries.map((e) => e.seq)).toEqual([1, 2, 3]);
		expect(textOf(store, 2)).toBe('abc');
	});

	it('refetches from before the first streaming entry after a reconnect', async () => {
		server.transcript = [user(1, 'hi'), assistant(2, 'Hel', 'Streaming')];
		server.thread = detail({ activeRunId: 'r1', activeRun: run('r1') });
		server.runs.set('r1', run('r1'));
		const store = createStore();
		await store.start();
		hub.emit('entry.delta', { threadId, seq: 2, text: 'lo' });
		runFlushes();
		expect(textOf(store, 2)).toBe('Hello');

		// While disconnected: the entry was sealed, a tool result appended and the run ended.
		server.transcript = [
			user(1, 'hi'),
			assistant(2, 'Hello world', 'Sealed', [
				{ toolCallId: 'tc1', name: 'web_fetch', argumentsJson: '{}' }
			]),
			toolResult(3, 'tc1'),
			assistant(4, 'Done')
		];
		server.thread = detail();
		const calls = server.threadCalls;
		hub.resync();
		await settle();

		expect(server.entryCalls.at(-1)).toEqual({ afterSeq: 1, limit: 100 });
		expect(store.entries.map((e) => e.seq)).toEqual([1, 2, 3, 4]);
		expect(store.entries[1].state).toBe('Sealed');
		expect(textOf(store, 2)).toBe('Hello world');
		expect(store.toolCalls.tc1.status).toBe('Succeeded');
		expect(server.threadCalls).toBe(calls + 1);
		expect(store.activeRun).toBeNull();
	});

	it('fetches what changed before the server confirmed the thread topic', async () => {
		server.transcript = [user(1, 'hi')];
		const store = createStore();
		await store.start();
		// The answer was appended after the load and before the server sent the thread's events.
		server.transcript = [user(1, 'hi'), assistant(2, 'Hello')];
		hub.confirm();
		await settle();
		expect(store.entries.map((e) => e.seq)).toEqual([1, 2]);
	});

	it('fetches again after the load when the topic is confirmed while loading', async () => {
		server.transcript = [user(1, 'hi')];
		const store = createStore();
		const started = store.start();
		hub.confirm();
		server.transcript = [user(1, 'hi'), assistant(2, 'Hello')];
		await started;
		await settle();
		expect(store.entries.map((e) => e.seq)).toEqual([1, 2]);
	});

	it('pages through a long gap after a reconnect', async () => {
		server.transcript = [user(1, 'hi')];
		const store = createStore();
		await store.start();
		server.transcript = Array.from({ length: 250 }, (_, i) => user(i + 1, `m${i + 1}`));
		hub.resync();
		await settle();
		expect(store.entries).toHaveLength(250);
		expect(server.entryCalls.slice(1).map((q) => q.afterSeq)).toEqual([1, 101, 201]);
	});

	it('tracks run status, the ended run and refreshes the detail for a queued run', async () => {
		server.thread = detail({ activeRunId: 'r1', activeRun: run('r1') });
		server.runs.set('r1', run('r1'));
		const store = createStore();
		await store.start();
		expect(store.activeRun?.id).toBe('r1');

		hub.emit('run.status', { runId: 'r1', threadId, agentId: 'a1', status: 'WaitingForInput' });
		expect(store.activeRun?.status).toBe('WaitingForInput');

		server.thread = detail({ activeRunId: 'r2', activeRun: run('r2', 'Queued') });
		hub.emit('run.status', {
			runId: 'r1',
			threadId,
			agentId: 'a1',
			status: 'Failed',
			errorCode: 'model_error',
			errorMessage: 'boom'
		});
		expect(store.activeRun).toBeNull();
		expect(store.lastEnded).toEqual({
			runId: 'r1',
			status: 'Failed',
			errorCode: 'model_error',
			errorMessage: 'boom'
		});
		await settle();
		expect(store.activeRun?.id).toBe('r2');

		hub.emit('run.status', { runId: 'r2', threadId, agentId: 'a1', status: 'Running' });
		expect(store.lastEnded).toBeNull();
		expect(store.activeRun?.status).toBe('Running');
	});

	it('tracks tool call status, progress and timings, and never reopens a finished call', async () => {
		server.thread = detail({ activeRunId: 'r1', activeRun: run('r1') });
		server.runs.set(
			'r1',
			run('r1', 'Running', [
				{
					id: 'tc0',
					stepId: 's',
					toolName: 'web_fetch',
					source: 'Builtin',
					arguments: {},
					status: 'Succeeded',
					startedAt: '2026-01-01T00:00:01Z',
					completedAt: '2026-01-01T00:00:02Z',
					resultPreview: null,
					resultEntrySeq: 3
				}
			])
		);
		const store = createStore();
		await store.start();
		await settle();
		expect(store.toolCalls.tc0).toMatchObject({
			status: 'Succeeded',
			startedAt: '2026-01-01T00:00:01Z'
		});

		hub.emit(
			'toolCall.status',
			{ toolCallId: 'tc1', runId: 'r1', status: 'Running' },
			'2026-01-01T00:00:05Z'
		);
		hub.emit('toolCall.progress', { toolCallId: 'tc1', runId: 'r1', message: 'Downloading' });
		expect(store.toolCalls.tc1).toEqual({
			status: 'Running',
			progress: 'Downloading',
			startedAt: '2026-01-01T00:00:05Z',
			completedAt: null
		});

		hub.emit(
			'toolCall.status',
			{ toolCallId: 'tc1', runId: 'r1', status: 'Failed' },
			'2026-01-01T00:00:08Z'
		);
		hub.emit(
			'toolCall.status',
			{ toolCallId: 'tc1', runId: 'r1', status: 'Running' },
			'2026-01-01T00:00:09Z'
		);
		hub.emit('toolCall.progress', { toolCallId: 'tc1', runId: 'r1', message: 'late' });
		expect(store.toolCalls.tc1).toEqual({
			status: 'Failed',
			progress: null,
			startedAt: '2026-01-01T00:00:05Z',
			completedAt: '2026-01-01T00:00:08Z'
		});
	});

	it('updates the title and refetches the plan on thread.updated, ignoring other threads', async () => {
		const store = createStore();
		await store.start();
		server.thread = detail({
			title: 'Renamed',
			plan: { items: [{ text: 'a', status: 'Done' }], updatedAt: '' }
		});

		hub.emit('thread.updated', {
			threadId: 'other',
			agentId: 'a1',
			title: 'X',
			lastEntryAt: null,
			archived: false
		});
		hub.emit('entry.appended', { threadId: 'other', seq: 1, entry: user(1, 'not mine') });
		expect(store.thread?.title).toBe('Chat');
		expect(store.entries).toHaveLength(0);

		hub.emit('thread.updated', {
			threadId,
			agentId: 'a1',
			title: 'Renamed',
			lastEntryAt: null,
			archived: false
		});
		expect(store.thread?.title).toBe('Renamed');
		await settle();
		expect(store.plan?.items).toEqual([{ text: 'a', status: 'Done' }]);
	});

	it('lists input requests without a response as pending', async () => {
		server.transcript = [
			entry(1, 'input.request', { inputRequestId: 'q1', kind: 'Question', request: {} }),
			entry(2, 'input.request', { inputRequestId: 'q2', kind: 'Question', request: {} }),
			entry(3, 'input.response', { inputRequestId: 'q1', response: {}, answeredBy: 'User' })
		];
		const store = createStore();
		await store.start();
		expect(store.pendingInputs.map((e) => e.seq)).toEqual([2]);
	});

	it('reports a missing thread as an error', async () => {
		const { toApiError } = await import('#lib/api/errors.ts');
		server.getThread = () => Promise.reject(toApiError(404, { errorCode: 'thread_not_found' }));
		const store = createStore();
		await store.start();
		expect(store.loading).toBe(false);
		expect(store.error?.errorCode).toBe('thread_not_found');
	});
});
