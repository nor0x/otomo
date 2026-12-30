import { api, unwrap, type Schemas } from './client.ts';

// Entry payloads as the server sends them (spec 02 "Entry", camelCase, enums as strings).

export type Thread = Schemas['ThreadDto'];
export type ThreadDetail = Schemas['ThreadDetailDto'];
export type Run = Schemas['RunDto'];
export type RunStatus = Schemas['RunStatus'];
export type ToolCallStatus = Schemas['ToolCallStatus'];
export type Plan = Schemas['PlanDto'];
export type EntryDto = Schemas['EntryDto'];

export interface FileRef {
	fileId: string;
	fileName: string;
	mimeType: string;
	sizeBytes: number;
}

export interface ToolCallRef {
	toolCallId: string;
	name: string;
	argumentsJson: string;
}

export type MentionRef = Schemas['MentionRef'];
export type IgnoredMention = Schemas['IgnoredMention'];
export type ThreadGuest = Schemas['ThreadGuestDto'];
export type ActiveGuestTurn = Schemas['ActiveGuestTurnDto'];

export interface UserMessagePayload {
	text: string;
	attachments: FileRef[];
	submittedBy: 'User' | 'Job' | 'Agent' | 'Webhook';
	/** The valid mentions (spec 23 §6.4); absent on older entries. */
	mentions?: MentionRef[];
	/** False when the message was for guests only. */
	addressesHost?: boolean;
	/** Set when the message is a click in a UI the agent produced (spec 27 §4.1). */
	uiAction?: UiActionPayload | null;
}

/** A click or form submit in an openui UI that sent a message (spec 27 §4.1). */
export interface UiActionPayload {
	source: {
		kind: 'Message' | 'Artifact';
		entrySeq?: number | null;
		blockIndex?: number | null;
		artifactId?: string | null;
		versionNumber?: number | null;
	};
	action: string;
	label: string;
	formName?: string | null;
	formState?: Record<string, unknown> | null;
	context?: unknown;
}

export type GuestTurnStatus = 'Completed' | 'Failed' | 'Cancelled';

/** `guest.turn`: a guest started answering a mention (spec 23 §6.5). */
export interface GuestTurnPayload {
	guestAgentId: string;
	guestThreadId: string;
	guestRunId: string;
	mentionSeq: number;
}

/** `guest.message`: a guest's answer, or how its turn ended (spec 23 §6.5). */
export interface GuestMessagePayload {
	guestAgentId: string;
	guestThreadId: string;
	guestRunId: string | null;
	mentionSeq: number;
	status: GuestTurnStatus;
	text: string;
	truncated: boolean;
	artifacts: { artifactId: string; artifactVersionId: string; title: string; kind: string }[];
	error?: { code: string; message: string } | null;
	images?: MessageImage[];
}

/** `mention.context` (guest threads): the host conversation a guest was brought into. */
export interface MentionContextPayload {
	hostThreadId: string;
	hostAgentId: string;
	hostSlug: string;
	hostName: string;
	hostThreadTitle: string;
	text: string;
}

/** The server's copy of a workspace image that a message's markdown shows; `source` is its destination in the text. */
export interface MessageImage {
	source: string;
	file: FileRef;
}

export interface AssistantMessagePayload {
	text: string;
	reasoning: string | null;
	toolCalls: ToolCallRef[];
	state: 'Streaming' | 'Complete' | 'Aborted';
	model: { connectionId: string; modelId: string } | null;
	stepId: string | null;
	/** Set when the message is sealed; missing in messages of older servers. */
	images?: MessageImage[];
}

export interface ToolContent {
	type: 'text' | 'json' | 'image';
	text?: string | null;
	json?: unknown;
	file?: FileRef | null;
}

export type ToolResultStatus = 'Ok' | 'Error' | 'Denied' | 'Interrupted' | 'Cancelled';

export interface ToolResultPayload {
	toolCallId: string;
	status: ToolResultStatus;
	content: ToolContent[];
	isTruncated: boolean;
}

export interface InputRequestPayload {
	inputRequestId: string;
	kind: string;
	request: unknown;
}

export interface InputResponsePayload {
	inputRequestId: string;
	response: unknown;
	answeredBy: 'User' | 'Timeout' | 'Cancelled';
}

export interface NoticePayload {
	level: 'Info' | 'Warning';
	code: string;
	text: string;
}

export interface ErrorPayload {
	code: string;
	message: string;
	retryable: boolean;
	/**
	 * What the user can do about it (external CLI agents, spec 08 and 28): install, signIn, acknowledgeTerms,
	 * chooseAccount, signInAccount or limits.
	 */
	action?: string | null;
	/** The CLI account the run used (spec 28). */
	accountId?: string | null;
	/** When the reached limit resets (`external_cli_limit_reached`). */
	resetsAt?: string | null;
}

/** An event of an external CLI otomo does not map (spec 08 §6.3): shown as text, never interpreted. */
export interface ExternalEventPayload {
	source: string;
	event: unknown;
}

export interface CompactionPayload {
	summary: string;
	replacesThroughSeq: number;
}

/** A delegation to another agent (spec 17 §6.2 step 5): links the child run and thread. */
export interface DelegationPayload {
	childAgentId: string;
	childThreadId: string;
	childRunId: string;
	mode: 'Wait' | 'Async';
	task?: string | null;
}

export interface PayloadByType {
	'user.message': UserMessagePayload;
	'assistant.message': AssistantMessagePayload;
	'tool.result': ToolResultPayload;
	'input.request': InputRequestPayload;
	'input.response': InputResponsePayload;
	notice: NoticePayload;
	error: ErrorPayload;
	compaction: CompactionPayload;
	delegation: DelegationPayload;
	'guest.turn': GuestTurnPayload;
	'guest.message': GuestMessagePayload;
	'mention.context': MentionContextPayload;
}

/** An entry in the thread store; `placeholder` marks one created from deltas before its `entry.appended`. */
export interface ThreadEntry extends Omit<EntryDto, 'payload'> {
	payload: unknown;
	placeholder?: boolean;
}

export function payloadOf<K extends keyof PayloadByType>(
	entry: ThreadEntry,
	type: K
): PayloadByType[K] | null {
	return entry.type === type ? (entry.payload as PayloadByType[K]) : null;
}

export const terminalRunStatuses: RunStatus[] = ['Completed', 'Failed', 'Cancelled', 'Interrupted'];

export function isTerminalRun(status: RunStatus): boolean {
	return terminalRunStatuses.includes(status);
}

export const terminalToolStatuses: ToolCallStatus[] = [
	'Succeeded',
	'Failed',
	'Denied',
	'Interrupted',
	'Cancelled'
];

/** A tool result's status as the matching `ToolCallStatus`. */
export function toolStatusOfResult(status: ToolResultStatus): ToolCallStatus {
	switch (status) {
		case 'Ok':
			return 'Succeeded';
		case 'Error':
			return 'Failed';
		default:
			return status;
	}
}

/** Realtime event payloads on `thread:<id>` and the workspace topic (spec 03 §5.7). */
export interface EntryEventData {
	threadId: string;
	seq: number;
	entry: EntryDto;
}

export interface EntryDeltaData {
	threadId: string;
	seq: number;
	text?: string;
	reasoning?: string;
	toolCall?: { index: number; id?: string; name?: string; argumentsDelta?: string };
}

export interface RunStatusData {
	runId: string;
	threadId: string;
	agentId: string;
	status: RunStatus;
	errorCode?: string | null;
	errorMessage?: string | null;
}

export interface ToolCallStatusData {
	toolCallId: string;
	runId: string;
	status: ToolCallStatus;
}

export interface ToolCallProgressData {
	toolCallId: string;
	runId: string;
	message: string;
}

export interface ThreadUpdatedData {
	threadId: string;
	agentId: string;
	title: string;
	lastEntryAt: string | null;
	archived: boolean;
}

export type EntriesPage = { items: EntryDto[]; hasMore: boolean };

export const threadKeys = {
	list: (agentId: string, archived = false) => ['threads', agentId, { archived }] as const,
	joined: (agentId: string) => ['threads', agentId, { role: 'guest' }] as const,
	detail: (id: string) => ['thread', id] as const,
	run: (id: string) => ['run', id] as const
};

/** Thread and run calls the chat uses (spec 06 §5.1). */
export const threadApi = {
	getThread: (id: string): Promise<ThreadDetail> =>
		unwrap(api.GET('/api/threads/{id}', { params: { path: { id } } })),
	getEntries: (
		id: string,
		query: { afterSeq?: number; beforeSeq?: number; limit?: number }
	): Promise<EntriesPage> =>
		unwrap(api.GET('/api/threads/{id}/entries', { params: { path: { id }, query } })),
	getRun: (id: string): Promise<Run> =>
		unwrap(api.GET('/api/runs/{id}', { params: { path: { id } } }))
};

export type ThreadApi = typeof threadApi;

export type SubmissionMode = 'Steer' | 'Queue';

/**
 * Sends a message to a thread (steer or queue while a run is active). The SPA's composers send `parseMentions` (spec 23
 * §6.4.1): `@slug` in the text brings other agents in.
 */
export function submitToThread(
	threadId: string,
	body: {
		requestId: string;
		text: string;
		attachments: string[];
		mode?: SubmissionMode;
		parseMentions?: boolean;
		/** A click in a UI of this thread (spec 27 §5.7): the server checks it and always queues it. */
		uiAction?: Schemas['UiActionDto'];
	}
): Promise<Schemas['SubmissionDto']> {
	return unwrap(
		api.POST('/api/threads/{id}/submissions', { params: { path: { id: threadId } }, body })
	);
}

/** Creates a thread with its first message. */
export function submitNewThread(
	agentId: string,
	body: { requestId: string; text: string; attachments: string[]; parseMentions?: boolean }
): Promise<Schemas['NewThreadSubmissionDto']> {
	return unwrap(
		api.POST('/api/agents/{agentId}/submissions', { params: { path: { agentId } }, body })
	);
}

export function cancelRun(runId: string): Promise<unknown> {
	return unwrap(api.POST('/api/runs/{id}/cancel', { params: { path: { id: runId } }, body: {} }));
}

/** Stops the thread's host run and its guest turns (spec 23 §6.5). */
export function stopThread(threadId: string): Promise<unknown> {
	return unwrap(api.POST('/api/threads/{id}/stop', { params: { path: { id: threadId } } }));
}

export function retryRun(runId: string, requestId: string): Promise<Schemas['RetryRunDto']> {
	return unwrap(
		api.POST('/api/runs/{id}/retry', { params: { path: { id: runId } }, body: { requestId } })
	);
}

/**
 * All threads of an agent (pages of 200), newest activity first; with `role: 'guest'` the host threads it joined as a
 * guest (spec 23 §5.1), newest turn first.
 */
export async function listThreads(
	agentId: string,
	archived = false,
	role: 'host' | 'guest' = 'host'
): Promise<Thread[]> {
	const items: Thread[] = [];
	let cursor: string | undefined;
	do {
		const page = await unwrap(
			api.GET('/api/agents/{agentId}/threads', {
				params: {
					path: { agentId },
					query: { archived, cursor, limit: 200, role: role === 'guest' ? 'guest' : undefined }
				}
			})
		);
		items.push(...page.items);
		cursor = page.nextCursor ?? undefined;
	} while (cursor);
	return items;
}

/** The agent's thread with the newest activity (the one `/agents/{id}` opens), or null when it has none. */
export async function latestThreadId(agentId: string): Promise<string | null> {
	const page = await unwrap(
		api.GET('/api/agents/{agentId}/threads', { params: { path: { agentId }, query: { limit: 1 } } })
	);
	return page.items[0]?.id ?? null;
}

/** Title and pin are last-writer-wins: threads have no ETag (spec 06 §9.1). */
export function updateThread(
	id: string,
	body: { title?: string; pinned?: boolean }
): Promise<Thread> {
	return unwrap(api.PATCH('/api/threads/{id}', { params: { path: { id } }, body }));
}

export function archiveThread(id: string, archive: boolean): Promise<unknown> {
	return archive
		? unwrap(api.POST('/api/threads/{id}/archive', { params: { path: { id } } }))
		: unwrap(api.POST('/api/threads/{id}/unarchive', { params: { path: { id } } }));
}

export function deleteThread(id: string): Promise<unknown> {
	return unwrap(api.DELETE('/api/threads/{id}', { params: { path: { id } } }));
}

/** Every entry of a thread, oldest first (for the export). */
export async function allEntries(id: string): Promise<EntryDto[]> {
	const items: EntryDto[] = [];
	let afterSeq = 0;
	for (;;) {
		const page = await threadApi.getEntries(id, { afterSeq, limit: 500 });
		items.push(...page.items);
		if (!page.hasMore || !page.items.length) return items;
		afterSeq = page.items[page.items.length - 1].seq;
	}
}
