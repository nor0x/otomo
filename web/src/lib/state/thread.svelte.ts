import { ApiError, toApiError } from '#lib/api/errors.ts';
import {
	isTerminalRun,
	terminalToolStatuses,
	threadApi,
	toolStatusOfResult,
	type AssistantMessagePayload,
	type EntryDeltaData,
	type EntryDto,
	type EntryEventData,
	type InputRequestPayload,
	type InputResponsePayload,
	type Plan,
	type Run,
	type RunStatus,
	type RunStatusData,
	type ThreadApi,
	type ThreadDetail,
	type ThreadEntry,
	type ThreadUpdatedData,
	type ToolCallProgressData,
	type ToolCallStatus,
	type ToolCallStatusData,
	type ToolResultPayload
} from '#lib/api/threads.ts';
import type { HubEvent } from '#lib/realtime/hub.svelte.ts';

/** The part of the realtime hub the store uses; tests pass a fake. */
export interface ThreadHub {
	subscribe(topics: string[], onSubscribed?: () => void): () => void;
	on<T = unknown>(type: string, handler: (event: HubEvent<T>) => void): () => void;
	onResynced(handler: () => void): () => void;
}

export interface ThreadStoreOptions {
	api?: Pick<ThreadApi, 'getThread' | 'getEntries' | 'getRun'>;
	/** Runs `flush` once, later; streaming text is applied in batches (spec 19 §5.5). */
	schedule?: (flush: () => void) => void;
	/** Delay before the thread detail (plan, active run) is refetched after a change. */
	detailDelayMs?: number;
	now?: () => Date;
}

/** What the chat knows about one tool call: from status events, results and run details. */
export interface ToolCallInfo {
	status: ToolCallStatus;
	progress: string | null;
	startedAt: string | null;
	completedAt: string | null;
}

/** The run that just ended, for the status line and the retry button. */
export interface EndedRun {
	runId: string;
	status: RunStatus;
	errorCode: string | null;
	errorMessage: string | null;
}

export const pageSize = 100;

/** At most one flush per 50 ms, aligned to an animation frame. */
export function throttledFrame(flush: () => void): void {
	setTimeout(() => {
		if (typeof requestAnimationFrame === 'function') requestAnimationFrame(flush);
		else flush();
	}, 50);
}

interface PendingDelta {
	text: string;
	reasoning: string;
	toolCalls: { index: number; id?: string; name?: string; argumentsDelta?: string }[];
}

/**
 * One open thread (spec 19 §5.5): loads the latest entries, then keeps them current from `thread:<id>` events.
 *
 * - `entry.appended` adds an entry; a gap in `seq` fetches the missing entries.
 * - `entry.delta` appends streamed text to the streaming entry, creating a placeholder if the delta comes first.
 * - `entry.updated` replaces an entry. Events for an entry that is already sealed are ignored.
 * - After a reconnect (`resynced`) it fetches everything after the last sealed entry and the thread detail again; so it
 *   does once the server confirms the thread's topic, if that comes after the load started.
 */
export class ThreadStore {
	readonly threadId: string;

	thread = $state<ThreadDetail | null>(null);
	entries = $state<ThreadEntry[]>([]);
	activeRun = $state<Run | null>(null);

	/** Text of the active run streams in: an assistant message is still open (spec 23 §6.2, "talking"). */
	get streaming(): boolean {
		return (
			!!this.activeRun &&
			this.entries.some((e) => e.state === 'Streaming' && e.type === 'assistant.message')
		);
	}
	plan = $state<Plan | null>(null);
	toolCalls = $state<Record<string, ToolCallInfo>>({});
	lastEnded = $state<EndedRun | null>(null);
	hasOlder = $state(false);
	loading = $state(true);
	loadingOlder = $state(false);
	error = $state<ApiError | null>(null);

	/** Input requests (spec 15) that have no response entry yet. */
	readonly pendingInputs = $derived.by(() => {
		// eslint-disable-next-line svelte/prefer-svelte-reactivity -- local to this derivation
		const answered = new Set<string>();
		for (const e of this.entries)
			if (e.type === 'input.response')
				answered.add((e.payload as InputResponsePayload).inputRequestId);
		return this.entries.filter(
			(e) =>
				e.type === 'input.request' &&
				!answered.has((e.payload as InputRequestPayload).inputRequestId)
		);
	});

	readonly #api: Pick<ThreadApi, 'getThread' | 'getEntries' | 'getRun'>;
	readonly #hub: ThreadHub;
	readonly #schedule: (flush: () => void) => void;
	readonly #detailDelay: number;
	readonly #now: () => Date;
	/* eslint-disable svelte/prefer-svelte-reactivity -- bookkeeping, not rendered */
	readonly #pending = new Map<number, PendingDelta>();
	readonly #runsFetched = new Set<string>();
	/* eslint-enable svelte/prefer-svelte-reactivity */
	readonly #cleanup: (() => void)[] = [];
	#queued: HubEvent[] | null = [];
	#flushScheduled = false;
	#fetching: Promise<void> | null = null;
	#refetchFrom: number | null = null;
	#resyncAfterLoad = false;
	#detailTimer: ReturnType<typeof setTimeout> | undefined;
	#disposed = false;

	constructor(threadId: string, hub: ThreadHub, options: ThreadStoreOptions = {}) {
		this.threadId = threadId;
		this.#hub = hub;
		this.#api = options.api ?? threadApi;
		this.#schedule = options.schedule ?? throttledFrame;
		this.#detailDelay = options.detailDelayMs ?? 150;
		// eslint-disable-next-line svelte/prefer-svelte-reactivity -- a timestamp, not state
		this.#now = options.now ?? (() => new Date());
	}

	/** Subscribes, then loads; events that arrive while loading are applied afterwards. */
	async start(): Promise<void> {
		const handle =
			<T>(apply: (data: T, event: HubEvent<T>) => void) =>
			(event: HubEvent<T>) => {
				if (this.#disposed) return;
				if (this.#queued) this.#queued.push(event);
				else apply(event.data, event);
			};
		// The load below may read the thread before the server sends its events: fetch what changed meanwhile.
		const subscribed = () => {
			if (this.#disposed) return;
			if (this.#queued) this.#resyncAfterLoad = true;
			else this.resync();
		};
		this.#cleanup.push(
			this.#hub.subscribe([`thread:${this.threadId}`], subscribed),
			this.#hub.on<EntryEventData>(
				'entry.appended',
				handle((d) => this.#onAppended(d))
			),
			this.#hub.on<EntryEventData>(
				'entry.updated',
				handle((d) => this.#onUpdated(d))
			),
			this.#hub.on<EntryDeltaData>(
				'entry.delta',
				handle((d) => this.#onDelta(d))
			),
			this.#hub.on<RunStatusData>(
				'run.status',
				handle((d) => this.#onRunStatus(d))
			),
			this.#hub.on<ToolCallStatusData>(
				'toolCall.status',
				// A guest turn card's run topic carries another thread's tool calls (spec 23 §7.6).
				handle((d, e) => {
					if (!e.topic?.startsWith('run:')) this.#onToolStatus(d, e);
				})
			),
			this.#hub.on<ToolCallProgressData>(
				'toolCall.progress',
				handle((d) => this.#onToolProgress(d))
			),
			this.#hub.on<ThreadUpdatedData>(
				'thread.updated',
				handle((d) => this.#onThreadUpdated(d))
			),
			this.#hub.onResynced(() => {
				if (!this.#disposed && !this.#queued) this.resync();
			})
		);
		try {
			const [detail, page] = await Promise.all([
				this.#api.getThread(this.threadId),
				this.#api.getEntries(this.threadId, { limit: pageSize })
			]);
			if (this.#disposed) return;
			this.#applyDetail(detail);
			this.entries = page.items.map(toEntry);
			this.hasOlder = page.hasMore;
			this.#seedToolCalls(this.entries);
		} catch (error) {
			this.error =
				error instanceof ApiError
					? error
					: toApiError(0, error instanceof Error ? error.message : undefined);
		} finally {
			this.loading = false;
		}
		const queued = this.#queued ?? [];
		this.#queued = null;
		for (const event of queued) this.#dispatch(event);
		if (this.#resyncAfterLoad && !this.#disposed && !this.error) this.resync();
		if (this.activeRun) void this.loadRun(this.activeRun.id);
	}

	dispose(): void {
		this.#disposed = true;
		clearTimeout(this.#detailTimer);
		for (const off of this.#cleanup) off();
		this.#cleanup.length = 0;
	}

	/** The highest sequence number of an entry the server confirmed (placeholders excluded). */
	get lastSeq(): number {
		for (let i = this.entries.length - 1; i >= 0; i--)
			if (!this.entries[i].placeholder) return this.entries[i].seq;
		return 0;
	}

	/** Loads the page before the oldest loaded entry. */
	async loadOlder(): Promise<void> {
		if (!this.hasOlder || this.loadingOlder || !this.entries.length) return;
		this.loadingOlder = true;
		try {
			const page = await this.#api.getEntries(this.threadId, {
				beforeSeq: this.entries[0].seq,
				limit: pageSize
			});
			const older = page.items.map(toEntry).filter((e) => !this.#find(e.seq));
			this.entries = [...older, ...this.entries];
			this.hasOlder = page.hasMore;
			this.#seedToolCalls(older);
		} finally {
			this.loadingOlder = false;
		}
	}

	/** Refetches what may have been missed: entries after the last sealed one, and the detail. */
	resync(): void {
		const firstStreaming = this.entries.find((e) => e.state === 'Streaming');
		const from = firstStreaming ? Math.min(this.lastSeq, firstStreaming.seq - 1) : this.lastSeq;
		void this.#fetchAfter(from);
		this.#refreshDetail(0);
	}

	/** Fetches a run's tool calls once (status and timings for the cards). */
	async loadRun(runId: string): Promise<void> {
		if (this.#runsFetched.has(runId)) return;
		this.#runsFetched.add(runId);
		let run: Run;
		try {
			run = await this.#api.getRun(runId);
		} catch {
			this.#runsFetched.delete(runId);
			return;
		}
		for (const call of run.toolCalls ?? []) {
			const known = this.toolCalls[call.id];
			// Events are newer than this snapshot unless the snapshot is final.
			const final = terminalToolStatuses.includes(call.status);
			this.toolCalls[call.id] = {
				status: final || !known ? call.status : known.status,
				progress: known?.progress ?? null,
				startedAt: call.startedAt ?? known?.startedAt ?? null,
				completedAt: call.completedAt ?? known?.completedAt ?? null
			};
		}
	}

	/** Applies the queued streaming deltas now (normally done by the scheduler). */
	flush(): void {
		this.#flushScheduled = false;
		for (const [seq, delta] of this.#pending) {
			const entry = this.#find(seq);
			if (!entry || entry.state !== 'Streaming') continue;
			const payload = entry.payload as AssistantMessagePayload;
			if (delta.text) payload.text += delta.text;
			if (delta.reasoning) payload.reasoning = (payload.reasoning ?? '') + delta.reasoning;
			for (const call of delta.toolCalls) {
				const existing = payload.toolCalls[call.index];
				payload.toolCalls[call.index] = {
					toolCallId: call.id ?? existing?.toolCallId ?? '',
					name: call.name ?? existing?.name ?? '',
					argumentsJson: (existing?.argumentsJson ?? '') + (call.argumentsDelta ?? '')
				};
			}
		}
		this.#pending.clear();
	}

	#dispatch(event: HubEvent): void {
		switch (event.type) {
			case 'entry.appended':
				return this.#onAppended(event.data as EntryEventData);
			case 'entry.updated':
				return this.#onUpdated(event.data as EntryEventData);
			case 'entry.delta':
				return this.#onDelta(event.data as EntryDeltaData);
			case 'run.status':
				return this.#onRunStatus(event.data as RunStatusData);
			case 'toolCall.status':
				return this.#onToolStatus(event.data as ToolCallStatusData, event);
			case 'toolCall.progress':
				return this.#onToolProgress(event.data as ToolCallProgressData);
			case 'thread.updated':
				return this.#onThreadUpdated(event.data as ThreadUpdatedData);
		}
	}

	#find(seq: number): ThreadEntry | undefined {
		// Recent entries are at the end.
		for (let i = this.entries.length - 1; i >= 0; i--) {
			if (this.entries[i].seq === seq) return this.entries[i];
			if (this.entries[i].seq < seq) return undefined;
		}
		return undefined;
	}

	/** Whether `seq` is older than the loaded window (an older page will bring it). */
	#beforeWindow(seq: number): boolean {
		return this.hasOlder && this.entries.length > 0 && seq < this.entries[0].seq;
	}

	#insert(entry: ThreadEntry): void {
		let i = this.entries.length;
		while (i > 0 && this.entries[i - 1].seq > entry.seq) i--;
		this.entries.splice(i, 0, entry);
	}

	/** Puts a server entry in place: new ones are inserted, streaming ones merged, sealed ones kept. */
	#merge(incoming: ThreadEntry): void {
		if (this.#beforeWindow(incoming.seq)) return;
		const existing = this.#find(incoming.seq);
		if (!existing) {
			this.#insert(incoming);
		} else if (existing.state === 'Sealed' && !existing.placeholder) {
			return; // sealed entries never change
		} else {
			const index = this.entries.indexOf(existing);
			this.entries[index] =
				incoming.state === 'Streaming' ? keepStreamedText(existing, incoming) : incoming;
			if (incoming.state === 'Sealed') this.#pending.delete(incoming.seq);
		}
		this.#seedToolCalls([incoming]);
	}

	#onAppended(data: EntryEventData): void {
		if (data.threadId !== this.threadId) return;
		const from = this.lastSeq;
		let gap = false;
		for (let seq = from + 1; seq < data.seq && !gap; seq++) gap = !this.#find(seq);
		this.#merge(toEntry(data.entry));
		if (gap) void this.#fetchAfter(from);
		// The detail lists the guests and their active turns (spec 23 §7.6).
		if (data.entry.type === 'guest.turn' || data.entry.type === 'guest.message')
			this.#refreshDetail(this.#detailDelay);
	}

	#onUpdated(data: EntryEventData): void {
		if (data.threadId !== this.threadId) return;
		this.#merge(toEntry(data.entry));
	}

	#onDelta(data: EntryDeltaData): void {
		if (data.threadId !== this.threadId || this.#beforeWindow(data.seq)) return;
		let entry = this.#find(data.seq);
		if (entry && entry.state !== 'Streaming') return;
		if (!entry) {
			entry = placeholder(data.seq, this.activeRun?.id ?? null, this.#now());
			this.#insert(entry);
		}
		let pending = this.#pending.get(data.seq);
		if (!pending)
			this.#pending.set(data.seq, (pending = { text: '', reasoning: '', toolCalls: [] }));
		if (data.text) pending.text += data.text;
		if (data.reasoning) pending.reasoning += data.reasoning;
		if (data.toolCall) pending.toolCalls.push(data.toolCall);
		if (!this.#flushScheduled) {
			this.#flushScheduled = true;
			this.#schedule(() => this.flush());
		}
	}

	#onRunStatus(data: RunStatusData): void {
		if (data.threadId !== this.threadId) return;
		if (isTerminalRun(data.status)) {
			this.lastEnded = {
				runId: data.runId,
				status: data.status,
				errorCode: data.errorCode ?? null,
				errorMessage: data.errorMessage ?? null
			};
			if (this.activeRun?.id === data.runId) this.activeRun = null;
		} else {
			this.lastEnded = null;
			if (this.activeRun?.id === data.runId) this.activeRun.status = data.status;
		}
		// A queued run may start next; the detail names the active run.
		this.#refreshDetail(this.#detailDelay);
	}

	#onToolStatus(data: ToolCallStatusData, event: HubEvent): void {
		const known = this.toolCalls[data.toolCallId];
		const at = event.ts || this.#now().toISOString();
		const final = terminalToolStatuses.includes(data.status);
		if (known && terminalToolStatuses.includes(known.status) && !final) return;
		this.toolCalls[data.toolCallId] = {
			status: data.status,
			progress: final ? null : (known?.progress ?? null),
			startedAt: known?.startedAt ?? (data.status === 'Running' ? at : null),
			completedAt: final ? (known?.completedAt ?? at) : null
		};
	}

	#onToolProgress(data: ToolCallProgressData): void {
		const known = this.toolCalls[data.toolCallId];
		if (known && terminalToolStatuses.includes(known.status)) return;
		this.toolCalls[data.toolCallId] = {
			status: known?.status ?? 'Running',
			progress: data.message,
			startedAt: known?.startedAt ?? null,
			completedAt: null
		};
	}

	#onThreadUpdated(data: ThreadUpdatedData): void {
		if (data.threadId !== this.threadId) return;
		if (this.thread) {
			this.thread.title = data.title;
			this.thread.lastEntryAt = data.lastEntryAt;
			this.thread.archived = data.archived;
		}
		// The plan changes with `thread.updated` (update_plan, spec 06 §5.4).
		this.#refreshDetail(this.#detailDelay);
	}

	/** Tool results seal a call's status even if its status events were missed. */
	#seedToolCalls(entries: ThreadEntry[]): void {
		for (const e of entries) {
			if (e.type !== 'tool.result' || e.placeholder) continue;
			const result = e.payload as ToolResultPayload;
			const known = this.toolCalls[result.toolCallId];
			this.toolCalls[result.toolCallId] = {
				status: toolStatusOfResult(result.status),
				progress: null,
				startedAt: known?.startedAt ?? null,
				completedAt: known?.completedAt ?? e.createdAt
			};
		}
	}

	#applyDetail(detail: ThreadDetail): void {
		this.thread = detail;
		this.activeRun = detail.activeRun ?? null;
		this.plan = detail.plan ?? null;
	}

	#refreshDetail(delay: number): void {
		clearTimeout(this.#detailTimer);
		this.#detailTimer = setTimeout(() => {
			if (this.#disposed) return;
			this.#api.getThread(this.threadId).then(
				(detail) => {
					if (this.#disposed) return;
					this.#applyDetail(detail);
					if (detail.activeRun) void this.loadRun(detail.activeRun.id);
				},
				() => {
					// Best effort; the next event or reconnect refreshes again.
				}
			);
		}, delay);
	}

	/** Fetches all entries after `afterSeq`; overlapping requests are merged into one follow-up. */
	async #fetchAfter(afterSeq: number): Promise<void> {
		this.#refetchFrom = Math.min(this.#refetchFrom ?? afterSeq, afterSeq);
		if (this.#fetching) return this.#fetching;
		this.#fetching = (async () => {
			try {
				while (this.#refetchFrom !== null && !this.#disposed) {
					let after = this.#refetchFrom;
					this.#refetchFrom = null;
					for (;;) {
						const page = await this.#api.getEntries(this.threadId, {
							afterSeq: after,
							limit: pageSize
						});
						if (this.#disposed) return;
						for (const item of page.items) this.#merge(toEntry(item));
						if (!page.hasMore || !page.items.length) break;
						after = page.items[page.items.length - 1].seq;
					}
				}
			} catch {
				// Best effort; the next gap or reconnect fetches again.
			} finally {
				this.#fetching = null;
			}
		})();
		return this.#fetching;
	}
}

function toEntry(dto: EntryDto): ThreadEntry {
	const entry: ThreadEntry = { ...dto, payload: structuredClone(dto.payload) };
	if (entry.type === 'assistant.message') {
		const p = entry.payload as Partial<AssistantMessagePayload>;
		p.text ??= '';
		p.reasoning ??= null;
		p.toolCalls ??= [];
	}
	return entry;
}

function placeholder(seq: number, runId: string | null, now: Date): ThreadEntry {
	const payload: AssistantMessagePayload = {
		text: '',
		reasoning: null,
		toolCalls: [],
		state: 'Streaming',
		model: null,
		stepId: null
	};
	return {
		id: `pending:${seq}`,
		seq,
		type: 'assistant.message',
		state: 'Streaming',
		runId,
		createdAt: now.toISOString(),
		payload,
		placeholder: true
	};
}

/**
 * A streaming entry from the server, keeping text already streamed here when the server's copy is behind
 * (its payload is flushed periodically, deltas arrive right away).
 */
function keepStreamedText(local: ThreadEntry, incoming: ThreadEntry): ThreadEntry {
	if (local.type !== 'assistant.message' || incoming.type !== 'assistant.message') return incoming;
	const mine = local.payload as AssistantMessagePayload;
	const theirs = incoming.payload as AssistantMessagePayload;
	const longer = (a: string | null, b: string | null) =>
		(a ?? '').length > (b ?? '').length && (a ?? '').startsWith(b ?? '') ? a : b;
	return {
		...incoming,
		payload: {
			...theirs,
			text: longer(mine.text, theirs.text) ?? '',
			reasoning: longer(mine.reasoning, theirs.reasoning),
			toolCalls: theirs.toolCalls.length ? theirs.toolCalls : mine.toolCalls
		}
	};
}
