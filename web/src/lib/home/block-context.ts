import { getContext, setContext } from 'svelte';

/** What blocks get from the design they are part of: its pack's assets (`assets/…` → URL). */
export interface DesignContext {
	readonly assets: Readonly<Record<string, string>>;
}

const key = Symbol('home-design');

export function setDesignContext(context: DesignContext): void {
	setContext(key, context);
}

export function designContext(): DesignContext {
	return getContext<DesignContext | undefined>(key) ?? { assets: {} };
}

/** Reads a string option. */
export function stringOption(options: Record<string, unknown>, name: string): string | undefined {
	const value = options[name];
	return typeof value === 'string' && value ? value : undefined;
}

/** Reads an integer option clamped to its schema's range. */
export function intOption(
	options: Record<string, unknown>,
	name: string,
	fallback: number,
	min: number,
	max: number
): number {
	const value = options[name];
	return typeof value === 'number' && Number.isFinite(value)
		? Math.min(max, Math.max(min, Math.round(value)))
		: fallback;
}

/** Reads an array of strings, keeping only allowed values when `allowed` is given. */
export function listOption<T extends string>(
	options: Record<string, unknown>,
	name: string,
	allowed?: readonly T[]
): T[] | undefined {
	const value = options[name];
	if (!Array.isArray(value)) return undefined;
	return value.filter(
		(item): item is T => typeof item === 'string' && (!allowed || allowed.includes(item as T))
	);
}
