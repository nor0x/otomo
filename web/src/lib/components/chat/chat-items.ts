import type {
	AssistantMessagePayload,
	FileRef,
	GuestMessagePayload,
	ExternalEventPayload,
	GuestTurnPayload,
	MentionContextPayload,
	InputResponsePayload,
	ThreadEntry,
	ToolCallStatus,
	ToolResultPayload
} from '#lib/api/threads.ts';
import { toolStatusOfResult } from '#lib/api/threads.ts';
import type { ToolCallInfo } from '#lib/state/thread.svelte.ts';

// Turns thread entries into what the message list shows (spec 19 §6.3).

export interface ToolCallView {
	id: string;
	name: string;
	argumentsJson: string;
	runId: string | null;
	status: ToolCallStatus;
	progress: string | null;
	result: ToolResultPayload | null;
	/** Milliseconds, when start and end are known. */
	durationMs: number | null;
	startedAt: string | null;
}

export type ChatItem =
	| { kind: 'user'; key: string; entry: ThreadEntry }
	| {
			kind: 'assistant';
			key: string;
			entry: ThreadEntry;
			payload: AssistantMessagePayload;
			/** The hits of the run's latest knowledge_search before this message, for `[n]` citations. */
			citations?: KnowledgeCitation[];
	  }
	| { kind: 'tool'; key: string; call: ToolCallView }
	| { kind: 'tool-group'; key: string; calls: ToolCallView[] }
	| { kind: 'notice'; key: string; entry: ThreadEntry }
	| { kind: 'error'; key: string; entry: ThreadEntry }
	| { kind: 'external'; key: string; entry: ThreadEntry }
	/** Two or more consecutive unmapped CLI events, shown as one collapsed row. */
	| { kind: 'external-group'; key: string; entries: ThreadEntry[] }
	| { kind: 'compaction'; key: string; entry: ThreadEntry }
	| { kind: 'input'; key: string; entry: ThreadEntry; response: InputResponsePayload | null }
	| { kind: 'artifact'; key: string; entry: ThreadEntry }
	| { kind: 'delegation'; key: string; entry: ThreadEntry }
	/** A guest turn that has not ended (spec 23 §7.6); an ended one is shown with its message. */
	| { kind: 'guest-turn'; key: string; entry: ThreadEntry; payload: GuestTurnPayload }
	| {
			kind: 'guest-message';
			key: string;
			entry: ThreadEntry;
			payload: GuestMessagePayload;
			/** Its turn, when the guest started one (a guest disabled before it started has none). */
			turn: GuestTurnPayload | null;
	  }
	| { kind: 'mention-context'; key: string; entry: ThreadEntry; payload: MentionContextPayload };

/** Built-in tools that only read; consecutive calls of these are shown as one group (spec 06 §5.4). */
export const readOnlyTools = new Set([
	'read_file',
	'list_files',
	'search_files',
	'knowledge_search',
	'load_skill',
	'get_agent_status'
]);

export function buildItems(
	entries: readonly ThreadEntry[],
	toolCalls: Readonly<Record<string, ToolCallInfo>>
): ChatItem[] {
	const results = new Map<string, ThreadEntry>();
	const responses = new Map<string, InputResponsePayload>();
	const turns = new Map<string, GuestTurnPayload>();
	const ended = new Set<string>();
	for (const e of entries) {
		if (e.type === 'guest.turn') {
			const turn = e.payload as GuestTurnPayload;
			turns.set(turn.guestRunId, turn);
		}
		if (e.type === 'guest.message') {
			const message = e.payload as GuestMessagePayload;
			if (message.guestRunId) ended.add(message.guestRunId);
		}
		if (e.type === 'tool.result') results.set((e.payload as ToolResultPayload).toolCallId, e);
		if (e.type === 'input.response') {
			const response = e.payload as InputResponsePayload;
			responses.set(response.inputRequestId, response);
		}
	}
	const items: ChatItem[] = [];
	const citationsByRun = new Map<string, KnowledgeCitation[]>();
	for (const entry of entries) {
		const key = entry.placeholder ? `p${entry.seq}` : entry.id;
		switch (entry.type) {
			case 'user.message':
				items.push({ kind: 'user', key, entry });
				break;
			case 'assistant.message': {
				const payload = entry.payload as AssistantMessagePayload;
				if (
					payload.text ||
					payload.reasoning ||
					(entry.state === 'Streaming' && !payload.toolCalls.length)
				)
					items.push({
						kind: 'assistant',
						key,
						entry,
						payload,
						citations: citationsByRun.get(entry.runId ?? '')
					});
				payload.toolCalls.forEach((ref, index) => {
					const id = ref.toolCallId || `${key}:${index}`;
					if (ref.name === 'knowledge_search') {
						const hits = knowledgeCitations(
							(results.get(id)?.payload as ToolResultPayload | undefined) ?? null
						);
						if (hits.length) citationsByRun.set(entry.runId ?? '', hits);
					}
					items.push({
						kind: 'tool',
						key: `tool:${id}`,
						call: toolView(id, ref.name, ref.argumentsJson, entry, results.get(id), toolCalls[id])
					});
				});
				break;
			}
			case 'tool.result': {
				const result = entry.payload as ToolResultPayload;
				// A result whose call is in an older page than the one loaded.
				if (!entries.some((e) => isCallOf(e, result.toolCallId)))
					items.push({
						kind: 'tool',
						key: `tool:${result.toolCallId}`,
						call: toolView(result.toolCallId, '', '', entry, entry, toolCalls[result.toolCallId])
					});
				break;
			}
			case 'notice':
				items.push({ kind: 'notice', key, entry });
				break;
			case 'error':
				items.push({ kind: 'error', key, entry });
				break;
			case 'compaction':
				items.push({ kind: 'compaction', key, entry });
				break;
			case 'input.request':
				items.push({
					kind: 'input',
					key,
					entry,
					response:
						responses.get((entry.payload as { inputRequestId: string }).inputRequestId) ?? null
				});
				break;
			case 'artifact.published':
				items.push({ kind: 'artifact', key, entry });
				break;
			case 'delegation':
				items.push({ kind: 'delegation', key, entry });
				break;
			case 'external.event':
				items.push({ kind: 'external', key, entry });
				break;
			case 'guest.turn': {
				const payload = entry.payload as GuestTurnPayload;
				if (!ended.has(payload.guestRunId)) items.push({ kind: 'guest-turn', key, entry, payload });
				break;
			}
			case 'guest.message': {
				const payload = entry.payload as GuestMessagePayload;
				const turn = payload.guestRunId ? (turns.get(payload.guestRunId) ?? null) : null;
				items.push({ kind: 'guest-message', key, entry, payload, turn });
				break;
			}
			case 'mention.context':
				items.push({
					kind: 'mention-context',
					key,
					entry,
					payload: entry.payload as MentionContextPayload
				});
				break;
			// input.response is shown on its request.
		}
	}
	return groupExternal(groupReadOnly(items));
}

function isCallOf(entry: ThreadEntry, toolCallId: string): boolean {
	return (
		entry.type === 'assistant.message' &&
		(entry.payload as AssistantMessagePayload).toolCalls.some((c) => c.toolCallId === toolCallId)
	);
}

function toolView(
	id: string,
	name: string,
	argumentsJson: string,
	callEntry: ThreadEntry,
	resultEntry: ThreadEntry | undefined,
	info: ToolCallInfo | undefined
): ToolCallView {
	const result = resultEntry ? (resultEntry.payload as ToolResultPayload) : null;
	const status: ToolCallStatus = result
		? toolStatusOfResult(result.status)
		: (info?.status ?? 'Pending');
	const startedAt = info?.startedAt ?? null;
	const completedAt = info?.completedAt ?? resultEntry?.createdAt ?? null;
	const durationMs =
		startedAt && completedAt ? Math.max(0, Date.parse(completedAt) - Date.parse(startedAt)) : null;
	return {
		id,
		name,
		argumentsJson,
		runId: callEntry.runId,
		status,
		progress: result ? null : (info?.progress ?? null),
		result,
		durationMs,
		startedAt
	};
}

/** Two or more consecutive read-only tool calls become one group. */
function groupReadOnly(items: ChatItem[]): ChatItem[] {
	const out: ChatItem[] = [];
	let run: ToolCallView[] = [];
	const close = () => {
		if (run.length >= 2) out.push({ kind: 'tool-group', key: `group:${run[0].id}`, calls: run });
		else for (const call of run) out.push({ kind: 'tool', key: `tool:${call.id}`, call });
		run = [];
	};
	for (const item of items) {
		if (item.kind === 'tool' && readOnlyTools.has(item.call.name)) {
			run.push(item.call);
			continue;
		}
		close();
		out.push(item);
	}
	close();
	return out;
}

/** Two or more consecutive external CLI events (progress heartbeats, thinking counters, ...) become one group. */
function groupExternal(items: ChatItem[]): ChatItem[] {
	const out: ChatItem[] = [];
	let run: ThreadEntry[] = [];
	const close = () => {
		if (run.length >= 2)
			out.push({ kind: 'external-group', key: `ext:${run[0].id}`, entries: run });
		else for (const entry of run) out.push({ kind: 'external', key: entry.id, entry });
		run = [];
	};
	for (const item of items) {
		if (item.kind === 'external') {
			run.push(item.entry);
			continue;
		}
		close();
		out.push(item);
	}
	close();
	return out;
}

const maxDetailChars = 100;

/** What an unmapped CLI event is, in one line: its subtype or type, plus the details worth a glance (text only). */
export function externalSummary(payload: ExternalEventPayload): { label: string; detail: string } {
	const event = (payload.event && typeof payload.event === 'object' ? payload.event : {}) as Record<
		string,
		unknown
	>;
	const str = (key: string) => (typeof event[key] === 'string' ? event[key].trim() : '');
	const num = (key: string) => (typeof event[key] === 'number' ? event[key] : null);
	const label = str('subtype') || str('type') || payload.source;
	const parts: string[] = [];
	if (str('tool_name')) parts.push(str('tool_name'));
	if (str('status')) parts.push(str('status'));
	const elapsed = num('elapsed_time_seconds');
	if (elapsed !== null) parts.push(`${elapsed}s`);
	const tokens = num('estimated_tokens');
	if (tokens !== null) parts.push(`~${tokens} tokens`);
	const text = str('description') || str('summary') || str('message');
	if (text) parts.push(text);
	let detail = parts.join(' · ').replace(/\s+/g, ' ');
	if (detail.length > maxDetailChars) detail = `${detail.slice(0, maxDetailChars - 1)}…`;
	return { label, detail };
}

/** "tool_progress ×3, thinking_tokens ×2": which events a group holds, most frequent first. */
export function externalGroupLabels(entries: readonly ThreadEntry[]): string {
	const counts = new Map<string, number>();
	for (const e of entries) {
		const { label } = externalSummary(e.payload as ExternalEventPayload);
		counts.set(label, (counts.get(label) ?? 0) + 1);
	}
	return [...counts]
		.sort((a, b) => b[1] - a[1])
		.map(([label, n]) => (n > 1 ? `${label} ×${n}` : label))
		.join(', ');
}

/** "Read 5 files", or a generic label for mixed groups. Returns an i18n key and values. */
export function groupLabel(calls: ToolCallView[]): { key: GroupKey; count: number } {
	const names = new Set(calls.map((c) => c.name));
	const only = names.size === 1 ? [...names][0] : null;
	const key: GroupKey =
		only === 'read_file'
			? 'chat.tool.group.read_file'
			: only === 'list_files'
				? 'chat.tool.group.list_files'
				: only === 'search_files'
					? 'chat.tool.group.search_files'
					: 'chat.tool.group.mixed';
	return { key, count: calls.length };
}

export type GroupKey =
	| 'chat.tool.group.read_file'
	| 'chat.tool.group.list_files'
	| 'chat.tool.group.search_files'
	| 'chat.tool.group.mixed';

/** A one-line summary of a tool call's arguments for its card. */
export function summarizeArguments(name: string, argumentsJson: string): string {
	let args: Record<string, unknown>;
	try {
		const parsed: unknown = JSON.parse(argumentsJson || '{}');
		if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return '';
		args = parsed as Record<string, unknown>;
	} catch {
		return '';
	}
	const str = (key: string) => {
		const value = args[key];
		return typeof value === 'string' ? value : '';
	};
	let summary: string;
	switch (name) {
		case 'shell':
			summary = str('command');
			break;
		case 'read_file':
		case 'write_file':
		case 'edit_file':
			summary = str('path');
			break;
		case 'list_files':
			summary = str('path') || str('glob') || '.';
			break;
		case 'search_files':
			summary = str('pattern');
			break;
		case 'web_fetch':
			summary = str('url');
			break;
		case 'update_plan': {
			// The step being worked on, else the first one.
			const steps = Array.isArray(args.items)
				? (args.items as { text?: unknown; status?: unknown }[])
				: [];
			const step = steps.find((i) => i.status === 'in_progress') ?? steps[0];
			summary = typeof step?.text === 'string' ? step.text : '';
			break;
		}
		case 'wait':
			summary = [typeof args.minutes === 'number' ? `${args.minutes} min` : '', str('reason')]
				.filter(Boolean)
				.join(' · ');
			break;
		case 'ask_user':
			summary = str('question');
			break;
		default:
			summary = Object.values(args).find((v): v is string => typeof v === 'string') ?? '';
	}
	summary = summary.replace(/\s+/g, ' ').trim();
	return summary.length > 120 ? `${summary.slice(0, 119)}…` : summary;
}

/**
 * The page a browser tool worked on (spec 10 §7): the URL from its result ("Page: … — <url> (tab …)", "Screenshot
 * of <url> saved as …"), else the `url` argument; null for other tools or before there is one.
 */
export function browserUrl(
	call: Pick<ToolCallView, 'name' | 'argumentsJson' | 'result'>
): string | null {
	if (!call.name.startsWith('browser_')) return null;
	const text = call.result?.content.find((c) => c.type === 'text')?.text ?? '';
	const page =
		/^Page: .* — (\S+) \(tab [^)]*\)$/m.exec(text) ?? /^Screenshot of (\S+) saved as /m.exec(text);
	if (page) return page[1];
	try {
		const args: unknown = JSON.parse(call.argumentsJson || '{}');
		const url = args && typeof args === 'object' ? (args as Record<string, unknown>).url : null;
		return typeof url === 'string' && url ? url : null;
	} catch {
		return null;
	}
}

/** The images of a tool result (screenshots), for thumbnails on the card. */
export function resultImages(result: ToolResultPayload | null): FileRef[] {
	return (result?.content ?? [])
		.filter((c) => c.type === 'image' && c.file?.mimeType.startsWith('image/'))
		.map((c) => c.file as FileRef);
}

/** The text of a tool result; images are named, or left out where they are shown (the expanded card). */
export function resultText(result: ToolResultPayload, nameImages = true): string {
	const shown = nameImages ? [] : resultImages(result);
	return result.content
		.filter((c) => !c.file || !shown.includes(c.file))
		.map((c) =>
			c.type === 'text'
				? (c.text ?? '')
				: c.type === 'json'
					? JSON.stringify(c.json, null, 2)
					: `[${c.file?.fileName ?? 'image'}]`
		)
		.join('\n');
}

/** Pretty-printed arguments, or the raw string when it is not JSON (still streaming). */
export function prettyArguments(argumentsJson: string): string {
	try {
		return JSON.stringify(JSON.parse(argumentsJson || '{}'), null, 2);
	} catch {
		return argumentsJson;
	}
}

/** A hit of a knowledge_search result as the agent saw it (spec 11 §5.1); `n` is what the agent cites as `[n]`. */
export interface KnowledgeCitation {
	n: number;
	title: string;
	knowledgeBase: string;
	page: number | null;
	headings: string[];
	text: string;
	score: number;
}

/** The hits of a knowledge_search result (JSON content with `results`), or none. */
export function knowledgeCitations(result: ToolResultPayload | null): KnowledgeCitation[] {
	if (!result || result.status !== 'Ok') return [];
	for (const content of result.content) {
		let value: unknown = content.type === 'json' ? content.json : null;
		if (content.type === 'text' && content.text?.trimStart().startsWith('{')) {
			try {
				value = JSON.parse(content.text);
			} catch {
				value = null;
			}
		}
		const hits = (value as { results?: unknown } | null)?.results;
		if (!Array.isArray(hits)) continue;
		return hits
			.filter((h): h is Record<string, unknown> => !!h && typeof h === 'object')
			.map((h) => ({
				n: typeof h.n === 'number' ? h.n : 0,
				title: typeof h.title === 'string' ? h.title : '',
				knowledgeBase: typeof h.knowledgeBase === 'string' ? h.knowledgeBase : '',
				page: typeof h.page === 'number' ? h.page : null,
				headings: Array.isArray(h.headings)
					? h.headings.filter((x): x is string => typeof x === 'string')
					: [],
				text: typeof h.text === 'string' ? h.text : '',
				score: typeof h.score === 'number' ? h.score : 0
			}))
			.filter((h) => h.n > 0);
	}
	return [];
}

/** "Base / Title, p. 3 › Heading" of a citation. */
export function citationSource(citation: KnowledgeCitation): string {
	let source = citation.knowledgeBase
		? `${citation.knowledgeBase} / ${citation.title}`
		: citation.title;
	if (citation.page != null) source += `, p. ${citation.page}`;
	if (citation.headings.length) source += ` › ${citation.headings.join(' › ')}`;
	return source;
}
