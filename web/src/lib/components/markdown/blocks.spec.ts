import { describe, expect, it } from 'vitest';
import { closeOpenFences, splitBlocks } from './blocks.ts';

describe('closeOpenFences', () => {
	it('closes a fence the stream left open', () => {
		expect(closeOpenFences('Here:\n\n```ts\nconst a = 1')).toEqual({
			text: 'Here:\n\n```ts\nconst a = 1\n```',
			open: true
		});
		expect(closeOpenFences('```\n')).toEqual({ text: '```\n```', open: true });
		expect(closeOpenFences('~~~~py\nx')).toEqual({ text: '~~~~py\nx\n~~~~', open: true });
	});

	it('leaves balanced fences and inline backticks alone', () => {
		const done = '```js\na\n```\n\nText with `code` and ``` inline';
		expect(closeOpenFences(done)).toEqual({ text: done, open: false });
		// A shorter or different fence does not close a longer one.
		expect(closeOpenFences('````\n```\nstill code').open).toBe(true);
		expect(closeOpenFences('```\n~~~\nstill code').open).toBe(true);
	});
});

describe('splitBlocks', () => {
	it('splits into top-level blocks and keeps earlier blocks stable while streaming', () => {
		const first = splitBlocks('# Title\n\nPara one.\n\n```py\nprint(1', true);
		expect(first.map((b) => b.raw.trim())).toEqual(['# Title', 'Para one.', '```py\nprint(1\n```']);
		expect(first.map((b) => b.open)).toEqual([false, false, true]);

		const later = splitBlocks('# Title\n\nPara one.\n\n```py\nprint(1)\n```\n\nDone', true);
		expect(later[0].raw).toBe(first[0].raw);
		expect(later[1].raw).toBe(first[1].raw);
		expect(later[2].open).toBe(false);
		expect(later).toHaveLength(4);
	});

	it('does not close fences when not streaming, and keeps documents with link definitions whole', () => {
		expect(splitBlocks('```\nopen', false)[0].open).toBe(false);
		expect(splitBlocks('See [x][1].\n\n[1]: https://example.com', false)).toHaveLength(1);
		expect(splitBlocks('   \n', true)).toEqual([]);
	});
});

describe('openui blocks (spec 27 §5.1)', () => {
	it('marks openui fences with their index and program', () => {
		const blocks = splitBlocks(
			'Intro\n\n```openui\nroot = Stack([a])\n```\n\n```js\nx\n```\n\n~~~OpenUI-Lang title="t"\nroot = Card("b")\n~~~',
			false
		);
		expect(blocks.map((b) => b.openui ?? null)).toEqual([
			null,
			{ index: 0, program: 'root = Stack([a])' },
			null,
			{ index: 1, program: 'root = Card("b")' }
		]);
	});

	it('streams an open block and leaves scripts as code', () => {
		const [block] = splitBlocks('```openui\nroot = Stack([', true);
		expect(block).toMatchObject({ open: true, openui: { index: 0, program: 'root = Stack([' } });
		expect(splitBlocks('```openui-js\nalert(1)\n```', false)[0].openui).toBeUndefined();
	});

	it('counts blocks nested in lists, as the server does, but renders them as code', () => {
		const blocks = splitBlocks(
			'- item\n\n  ```openui\n  root = Card("nested")\n  ```\n\n```openui\nroot = Card("top")\n```',
			false
		);
		expect(blocks.map((b) => b.openui ?? null)).toEqual([
			null,
			{ index: 1, program: 'root = Card("top")' }
		]);
	});

	it('renders at most 8 blocks per message as UI', () => {
		const text = Array.from(
			{ length: 10 },
			(_, i) => `\`\`\`openui\nroot = Card("${i}")\n\`\`\``
		).join('\n\n');
		const blocks = splitBlocks(text, false);
		expect(blocks).toHaveLength(10);
		expect(blocks.filter((b) => b.openui).map((b) => b.openui!.index)).toEqual([
			0, 1, 2, 3, 4, 5, 6, 7
		]);
	});
});
