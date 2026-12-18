import { getContext, setContext } from 'svelte';

/** A script block a design uses, as the server resolved it (spec 26 §4.5, §5.6). */
export interface ScriptBlockInfo {
	/** As the design writes it: `script:<name>` or `script:<author>/<pack>#<name>`. */
	type: string;
	ref: string;
	title: string;
	data: string[];
	intents: string[];
	storage: boolean;
	background: 'transparent' | 'theme';
	/** The frame document: the block's HTML with its files and the SDK inlined. */
	frameUrl: string;
	/** The block pack's `assets/` files → URLs. */
	assets: Readonly<Record<string, string>>;
}

/** Theme tokens per scheme, for script blocks (`--otomo-*`). */
export interface DesignTheme {
	scheme: string;
	light: Readonly<Record<string, string>>;
	dark: Readonly<Record<string, string>>;
}

/**
 * What blocks get from the design they are part of: its reference, its pack's assets (`assets/…` → URL), the script
 * blocks it uses and its theme.
 */
export interface DesignContext {
	readonly ref?: string;
	readonly assets: Readonly<Record<string, string>>;
	readonly scriptBlocks?: Readonly<Record<string, ScriptBlockInfo>>;
	readonly theme?: DesignTheme | null;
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
