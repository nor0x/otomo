// Unsent text of the chat's message boxes (spec 19 §6.3): one draft per agent and thread, and one per agent for its new
// chat. The text lives in memory, so navigating never loses it, and in sessionStorage, so a reload of the tab keeps it.

const prefix = 'otomo.draft.';

export class MessageDraft {
	readonly #key: string;
	#text = $state('');
	/** The text as `compose` left it, until the user changes it. */
	#composed: string | null = null;

	constructor(key: string) {
		this.#key = key;
		try {
			this.#text = sessionStorage.getItem(key) ?? '';
		} catch {
			// No storage: the draft lives as long as the page.
		}
	}

	get text(): string {
		return this.#text;
	}

	/** Written through at once, so the text also counts when the view goes away right after (send, `/new`). */
	set text(value: string) {
		this.#text = value;
		try {
			// Removed first: when the new text does not fit, a reload must not bring back an older one.
			sessionStorage.removeItem(this.#key);
			if (value) sessionStorage.setItem(this.#key, value);
		} catch {
			// Storage full or unavailable: the draft lives as long as the page.
		}
	}

	/**
	 * Puts text from elsewhere in the app (the `compose` intent, spec 26 §6.6) into the box. Text the user typed stays
	 * below it, so a slash command keeps its place at the start; earlier composed text left unchanged is replaced.
	 */
	compose(value: string): void {
		const typed = this.#text === this.#composed ? '' : this.#text.trim();
		this.text = typed ? `${value.trimEnd()}\n\n${typed}` : value;
		this.#composed = typed ? null : value;
	}
}

// Shared, so a send that finishes after the user left and came back also empties the box now on screen.
/* eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup; the drafts themselves are reactive */
const drafts = new Map<string, MessageDraft>();

/** The draft for a thread of `agentId`, or with `threadId` null for the agent's new chat. */
export function messageDraft(agentId: string, threadId: string | null): MessageDraft {
	const key = `${prefix}${agentId}.${threadId ?? 'new'}`;
	let draft = drafts.get(key);
	if (!draft) drafts.set(key, (draft = new MessageDraft(key)));
	return draft;
}

/** Forgets every draft; signing out does this, so the next user of the tab does not see them. */
export function clearMessageDrafts(): void {
	for (const draft of drafts.values()) draft.text = '';
	drafts.clear();
	try {
		for (const key of Object.keys(sessionStorage))
			if (key.startsWith(prefix)) sessionStorage.removeItem(key);
	} catch {
		// No storage, nothing kept.
	}
}
