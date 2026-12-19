import type { OpenUiAction } from './actions.ts';

/**
 * How a markdown text renders its `openui` blocks (spec 27 §6.1). Without it, blocks stay code: markdown inside a
 * UI (`Text`) never nests UIs.
 */
export interface MarkdownOpenUi {
	/** The entry was stopped: blocks render as far as they parse, without queries. */
	aborted?: boolean;
	/** Where a block keeps its state (§6.2). */
	stateKey?: (index: number) => string | null;
	onaction?: (index: number, action: OpenUiAction) => void;
	onsave?: (index: number, source: string) => void;
}

type OpenUiBlockComponent = (typeof import('./OpenUiBlock.svelte'))['default'];

let loaded: OpenUiBlockComponent | null = null;
let loading: Promise<OpenUiBlockComponent> | null = null;

/** The renderer is a chunk of its own, loaded with the first message that has a block. */
export function openUiBlock(): OpenUiBlockComponent | null {
	return loaded;
}

export function loadOpenUiBlock(): Promise<OpenUiBlockComponent> {
	loading ??= import('./OpenUiBlock.svelte').then((m) => (loaded = m.default));
	return loading;
}
