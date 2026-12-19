/**
 * Limits of OpenUI programs (spec 27 §4.4). `Otomo.OpenUi.OpenUiLimits` has the same values; a test compares them.
 */
export const OPENUI_LIMITS = {
	/** UTF-8 bytes of one program. */
	programBytes: 64 * 1024,
	blocksPerMessage: 8,
	statements: 2000,
	renderedNodes: 5000,
	depth: 32,
	tableRows: 1000,
	/** Seconds; a shorter Query refresh is raised to this. */
	minRefreshSeconds: 30,
	actionPayloadBytes: 32 * 1024,
	actionLabelChars: 200,
	actionMessageChars: 4000
} as const;
