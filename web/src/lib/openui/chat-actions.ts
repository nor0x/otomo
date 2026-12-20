import { getContext, setContext } from 'svelte';
import { routeFor } from '#lib/home/intents.ts';
import type { OpenUiAction } from './actions.ts';

// What a click in a UI of a thread message does (spec 27 §6.3, OU-06). The chat view provides the host: sending,
// the composer, the link dialog and toasts live outside the message.

export type UiSource =
	| { kind: 'Message'; entrySeq: number; blockIndex: number }
	| { kind: 'Artifact'; artifactId: string; versionNumber: number };

/** The `uiAction` of a message sent by `@ToAssistant` (spec 27 §4.1). */
export interface UiActionBody {
	source: UiSource;
	action: 'continue_conversation';
	label: string;
	formName: string | null;
	formState: Record<string, unknown> | null;
	context: unknown;
}

export interface ChatUiHost {
	/** The thread's agent, for `@Navigate` routes that need one. */
	agentId(): string;
	/** Sends the message; it is queued behind an active run. Resolves false when it failed. */
	send(text: string, uiAction: UiActionBody): Promise<boolean>;
	/** Prefills the composer; the user sends. */
	compose(text: string): void;
	/** Shows the "Open link?" dialog. */
	openUrl(url: string): void;
	/** Shows a toast with "Copy"; the user's click copies. */
	copy(text: string): void;
	goto(path: string): void;
	/** Tells the user why an action did nothing. */
	refuse(reason: string): void;
	/** Downloads a `data/…` file of the shown artifact version; absent where downloads are refused (messages). */
	download?(path: string): void;
	/** "Save as artifact" for block `blockIndex` of the message at `entrySeq` (spec 27 §6.6); absent: no menu item. */
	save?(entrySeq: number, blockIndex: number): void;
}

const key = Symbol('openui-chat-actions');

/** Lets the thread's assistant messages run their UIs' actions; call while the chat view initializes. */
export function setChatActions(host: ChatUiHost): ChatActionRunner {
	const runner = new ChatActionRunner(host);
	setContext(key, runner);
	return runner;
}

export function getChatActions(): ChatActionRunner | undefined {
	return getContext<ChatActionRunner | undefined>(key);
}

const idPattern = /^[0-9a-fA-F-]{36}$/;

/** The path of `@Navigate(route, id?)` from a thread: agent routes take the thread's agent unless `id` names one. */
export function navigatePath(route: string, id: string | null, agentId: string): string | null {
	const agentRoute = route === 'agent' || route.startsWith('agent.');
	if (agentRoute) return routeFor(route, { agent: id && idPattern.test(id) ? id : agentId });
	return routeFor(route, { agent: agentId, id });
}

/**
 * Runs a checked action of block `blockIndex` in entry `entrySeq`. `@ToAssistant` sends one message per control at a time:
 * a second click on it while the first is on its way or just sent (a double click) does nothing.
 */
export class ChatActionRunner {
	readonly #sending = new Set<string>();

	constructor(
		private readonly host: ChatUiHost,
		private readonly cooldownMs = 1000
	) {}

	/** The host's agent, for UIs outside a message (question cards). */
	get agentId(): string {
		return this.host.agentId();
	}

	/** Prefills the host's composer (a question UI's `@Compose` in the chat). */
	compose(text: string): void {
		this.host.compose(text);
	}

	/** Whether the host can save a block as an artifact. */
	get canSave(): boolean {
		return !!this.host.save;
	}

	save(entrySeq: number, blockIndex: number): void {
		this.host.save?.(entrySeq, blockIndex);
	}

	async run(entrySeq: number, blockIndex: number, action: OpenUiAction): Promise<void> {
		return this.runFrom({ kind: 'Message', entrySeq, blockIndex }, action);
	}

	/** Runs a checked action of the UI at `source`: a block of a message or an artifact version. */
	async runFrom(source: UiSource, action: OpenUiAction): Promise<void> {
		const host = this.host;
		switch (action.kind) {
			case 'send': {
				const busy = `${JSON.stringify(source)}:${action.label}`;
				if (this.#sending.has(busy)) return;
				this.#sending.add(busy);
				try {
					await host.send(action.message, {
						source,
						action: 'continue_conversation',
						label: action.label,
						formName: action.formName,
						formState: action.formState,
						context: action.context ?? null
					});
				} finally {
					setTimeout(() => this.#sending.delete(busy), this.cooldownMs);
				}
				return;
			}
			case 'openUrl':
				host.openUrl(action.url);
				return;
			case 'navigate': {
				const path = navigatePath(action.route, action.id, host.agentId());
				if (path) host.goto(path);
				else host.refuse(`There is no such route, or an ID is missing: ${action.route}.`);
				return;
			}
			case 'compose':
				host.compose(action.text);
				return;
			case 'copy':
				host.copy(action.text);
				return;
			case 'download':
				if (host.download) host.download(action.path);
				else host.refuse('Downloads work in artifacts only.');
				return;
		}
	}
}
