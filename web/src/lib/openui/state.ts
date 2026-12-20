import { OPENUI_LIMITS } from './limits.ts';

// Program state kept per tab (spec 27 §6.2): `$variables` and form fields under a key of the block's place.

const prefix = 'otomo.openui.';

export function loadState(key: string | null | undefined): Record<string, unknown> | undefined {
	if (!key) return undefined;
	try {
		const raw = sessionStorage.getItem(prefix + key);
		const value: unknown = raw ? JSON.parse(raw) : undefined;
		return value !== null && typeof value === 'object' && !Array.isArray(value)
			? (value as Record<string, unknown>)
			: undefined;
	} catch {
		return undefined;
	}
}

export function saveState(key: string | null | undefined, state: Record<string, unknown>): void {
	if (!key) return;
	try {
		const raw = JSON.stringify(state);
		// State as large as an action payload is not worth keeping; the program starts over instead.
		if (raw.length > OPENUI_LIMITS.actionPayloadBytes) sessionStorage.removeItem(prefix + key);
		else sessionStorage.setItem(prefix + key, raw);
	} catch {
		// Storage full or unavailable: state lives as long as the page.
	}
}

/** The key of a block in a thread message: the entry's id stands for its thread and seq. */
export const messageStateKey = (entryId: string, block: number) => `${entryId}.${block}`;
