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
