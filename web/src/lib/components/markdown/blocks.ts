import { Lexer } from 'marked';
import { OPENUI_LIMITS } from '#lib/openui/limits.ts';
import { extractOpenUiFences } from '#lib/openui/fences.ts';

// Streaming-safe block splitting (spec 19 UI-07). Pure functions: no DOM.

const openingFence = /^ {0,3}(`{3,}|~{3,})(.*)$/;
const closingFence = /^ {0,3}(`{3,}|~{3,})\s*$/;

/**
 * Closes a code fence the text leaves open (a model streaming a code block), so a partial block renders as code
 * instead of flashing as a paragraph with backticks.
 */
export function closeOpenFences(src: string): { text: string; open: boolean } {
	let fence: string | null = null;
	for (const line of src.split('\n')) {
		if (fence === null) {
			const m = openingFence.exec(line);
			// A backtick fence's info string may not contain backticks (CommonMark).
			if (m && !(m[1][0] === '`' && m[2].includes('`'))) fence = m[1];
		} else {
			const m = closingFence.exec(line);
			if (m && m[1][0] === fence[0] && m[1].length >= fence.length) fence = null;
		}
	}
	if (fence === null) return { text: src, open: false };
	return { text: `${src}${src.endsWith('\n') ? '' : '\n'}${fence}`, open: true };
}

export interface MarkdownBlock {
	/** The markdown of this block. */
	raw: string;
	/** The block is a code block whose closing fence has not arrived yet. */
	open: boolean;
	/** An `openui` block (spec 27 §5.1) to render as UI: its program and its index among the text's blocks. */
	openui?: { index: number; program: string };
}

/**
 * Splits markdown into top-level blocks. While streaming only the last block changes, so a renderer keyed by index
 * leaves the finished blocks (and their highlighted code) alone. Text with reference-style link definitions stays
 * one block, since definitions apply to the whole document.
 */
export function splitBlocks(src: string, streaming: boolean): MarkdownBlock[] {
	const { text, open } = streaming ? closeOpenFences(src) : { text: src, open: false };
	if (!text.trim()) return [];
	const tokens = Lexer.lex(text, { gfm: true });
	if (Object.keys(tokens.links).length > 0) return [{ raw: text, open }];
	// openui blocks are numbered as the server numbers them; a top-level code token is one when its fence line
	// opens one. Blocks past the per-message limit stay code (spec 27 §4.4).
	const fences = new Map(extractOpenUiFences(text).map((f) => [f.line, f]));
	const blocks: MarkdownBlock[] = [];
	let line = 0;
	for (const token of tokens) {
		const start = line;
		line += token.raw.split('\n').length - 1;
		if (token.type === 'space') {
			if (blocks.length) blocks[blocks.length - 1].raw += token.raw;
			continue;
		}
		const fence = token.type === 'code' ? fences.get(start) : undefined;
		blocks.push(
			fence && fence.index < OPENUI_LIMITS.blocksPerMessage
				? { raw: token.raw, open: false, openui: { index: fence.index, program: fence.program } }
				: { raw: token.raw, open: false }
		);
	}
	if (open && blocks.length) blocks[blocks.length - 1].open = true;
	return blocks;
}
