import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createParser, type LibraryJSONSchema } from '@openuidev/lang-core';
import { describe, expect, it } from 'vitest';
import { extractOpenUiFences } from './fences.ts';
import { definitions } from './library/schema.ts';

// The gallery program of the OU-10 axe check (tests/e2e/scripts/openui-gallery.json) must keep using every component of
// the library and parse without errors, so the check covers what agents can render.

const repo = join(import.meta.dirname, '..', '..', '..', '..');
const read = (path: string) => JSON.parse(readFileSync(join(repo, path), 'utf8')) as unknown;

describe('the gallery program', () => {
	const script = read('web/tests/e2e/scripts/openui-gallery.json') as {
		turns: { text: string[] }[];
	};
	const [block] = extractOpenUiFences(script.turns[0].text.join(''));
	const { root, schema } = read('src/Otomo.OpenUi/Library/otomo.spec.json') as {
		root: string;
		schema: LibraryJSONSchema;
	};

	it('uses every component', () => {
		const missing = Object.keys(definitions).filter((name) => !block.program.includes(`${name}(`));
		expect(missing).toEqual([]);
	});

	it('parses without errors', () => {
		const result = createParser(schema, root).parse(block.program);
		expect(result.meta.errors).toEqual([]);
		expect(result.meta.unresolved).toEqual([]);
		expect(result.meta.orphaned).toEqual([]);
	});
});
