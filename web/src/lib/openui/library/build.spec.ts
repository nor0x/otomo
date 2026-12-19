import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { buildLibrarySpec, buildPrompt } from './build.ts';
import { components, queryTools } from './schema.ts';

const repo = join(import.meta.dirname, '..', '..', '..', '..', '..');

describe('the generated library spec and prompt (spec 27 §5.2)', () => {
	const spec = buildLibrarySpec();
	const prompt = buildPrompt(spec);

	it('match the checked-in files (npm run gen:openui)', () => {
		const checkedInSpec = readFileSync(
			join(repo, 'src/Otomo.OpenUi/Library/otomo.spec.json'),
			'utf8'
		);
		const checkedInPrompt = readFileSync(join(repo, 'src/Otomo.Runtime/Prompts/openui.md'), 'utf8');
		expect(JSON.parse(checkedInSpec)).toEqual(spec);
		expect(checkedInPrompt).toBe(prompt);
	});

	it('lists every component and query tool', () => {
		for (const c of components) expect(prompt).toContain(`${c.name}(`);
		for (const t of queryTools) expect(prompt).toContain(`- ${t.name}(`);
		expect(Object.keys(spec.components)).toEqual(components.map((c) => c.name));
	});

	it('offers no mutations (D77)', () => {
		expect(prompt.replaceAll('no Mutation()', '')).not.toContain('Mutation');
		expect(prompt).toContain('```openui');
	});
});
