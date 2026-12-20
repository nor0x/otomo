import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createParser, type LibraryJSONSchema } from '@openuidev/lang-core';
import { describe, expect, it } from 'vitest';
import { extractOpenUiFences } from './fences.ts';

// The cross-check of spec 27 §10 (D76): Otomo.OpenUi.Tests writes what the C# parser makes of every fixture program
// and every example of the prompt to tests/fixtures/openui/crosscheck.json; lang-core must agree on each.

const repo = join(import.meta.dirname, '..', '..', '..', '..');

interface Entry {
	id: string;
	library: 'fixture' | 'otomo';
	program: string;
	root: string | null;
	errors: { code: string; statementId: string | null; severity: string }[];
	unresolved: string[];
	orphans: string[];
	incomplete: boolean;
	statements: number;
}

const read = (path: string) => JSON.parse(readFileSync(join(repo, path), 'utf8')) as unknown;
const { programs, fences } = read('tests/fixtures/openui/crosscheck.json') as {
	programs: Entry[];
	fences: { markdown: string; blocks: { index: number; program: string }[] }[];
};

type Spec = { root: string; schema: LibraryJSONSchema };
const parsers = {
	fixture: (({ root, schema }: Spec) => createParser(schema, root))(
		read('tests/fixtures/openui/1.0/library.json') as Spec
	),
	otomo: (({ root, schema }: Spec) => createParser(schema, root))(
		read('src/Otomo.OpenUi/Library/otomo.spec.json') as Spec
	)
};

const errorKey = (e: { code: string; statementId?: string | null; severity?: string }) =>
	`${e.code}@${e.statementId ?? ''}:${e.severity ?? 'error'}`;

describe('the C# parser agrees with lang-core (crosscheck.json)', () => {
	it('covers the fixtures and the prompt examples', () => {
		expect(programs.filter((p) => p.library === 'fixture').length).toBeGreaterThan(50);
		expect(programs.filter((p) => p.library === 'otomo').length).toBe(4);
	});

	it.each(programs.map((p) => [p.id, p] as const))('%s', (_id, entry) => {
		const result = parsers[entry.library].parse(entry.program);
		const actual = {
			errors: result.meta.errors.map(errorKey).sort(),
			unresolved: [...new Set(result.meta.unresolved)].sort(),
			orphans: [...result.meta.orphaned].sort(),
			incomplete: result.meta.incomplete,
			statements: result.meta.statementCount
		};
		const expected = {
			errors: entry.errors.map(errorKey).sort(),
			unresolved: entry.unresolved,
			orphans: entry.orphans,
			incomplete: entry.incomplete,
			statements: entry.statements
		};
		expect(actual).toEqual(expected);
		if (result.root) expect(result.root.statementId).toBe(entry.root);
	});
});

describe('the SPA finds the openui blocks the server finds (crosscheck.json)', () => {
	it.each(fences.map((f, i) => [i, f] as const))('sample %i', (_i, { markdown, blocks }) => {
		expect(extractOpenUiFences(markdown).map(({ index, program }) => ({ index, program }))).toEqual(
			blocks
		);
	});
});
