/**
 * The `openui` blocks of markdown (spec 27 §5.1), found exactly as `Otomo.OpenUi.OpenUiFences.Extract` finds them, so
 * the SPA and the server number blocks alike: CommonMark fences (up to three spaces of indent, three or more
 * backticks or tildes, closed by a fence of the same character at least as long; an unclosed block runs to the end)
 * whose info string's first word is `openui` or `openui-lang`, in any case. crosscheck.spec.ts compares both.
 */

export interface OpenUiFence {
	/** The block's index among the text's openui blocks. */
	index: number;
	program: string;
	/** The line (from 0) of the opening fence. */
	line: number;
}

export function isOpenUiTag(tag: string | undefined | null): boolean {
	const lower = (tag ?? '').toLowerCase();
	return lower === 'openui' || lower === 'openui-lang';
}

const indentOf = (line: string) => line.length - line.replace(/^ +/, '').length;

function opener(
	raw: string
): { marker: string; length: number; indent: number; tag: string } | null {
	const line = raw.replace(/\r$/, '');
	const indent = indentOf(line);
	const marker = line[indent];
	if (indent > 3 || (marker !== '`' && marker !== '~')) return null;
	let end = indent;
	while (line[end] === marker) end++;
	const length = end - indent;
	if (length < 3) return null;
	const info = line.slice(end).trim();
	if (marker === '`' && info.includes('`')) return null;
	return { marker, length, indent, tag: info.split(/[ \t]/)[0] };
}

function closes(raw: string, marker: string, length: number): boolean {
	const line = raw.replace(/\r$/, '');
	const indent = indentOf(line);
	if (indent > 3) return false;
	let end = indent;
	while (line[end] === marker) end++;
	return end - indent >= length && line.slice(end).trim() === '';
}

export function extractOpenUiFences(markdown: string): OpenUiFence[] {
	const blocks: OpenUiFence[] = [];
	const lines = markdown.split('\n');
	for (let i = 0; i < lines.length; i++) {
		const open = opener(lines[i]);
		if (!open) continue;
		const start = i;
		const body: string[] = [];
		for (i++; i < lines.length; i++) {
			if (closes(lines[i], open.marker, open.length)) break;
			const line = lines[i].replace(/\r$/, '');
			body.push(line.slice(Math.min(open.indent, indentOf(line))));
		}
		if (isOpenUiTag(open.tag))
			blocks.push({ index: blocks.length, program: body.join('\n'), line: start });
	}
	return blocks;
}
