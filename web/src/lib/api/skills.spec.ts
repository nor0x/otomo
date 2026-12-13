import { describe, expect, it } from 'vitest';
import {
	encodeSkillPath,
	fileTree,
	skillBody,
	skillNamePattern,
	type SkillFile
} from './skills.ts';

const file = (path: string): SkillFile => ({
	path,
	sizeBytes: 1,
	sha256: '',
	isText: true,
	executable: false
});

describe('skill helpers', () => {
	it('strips the frontmatter for the preview', () => {
		expect(skillBody('---\nname: a\ndescription: b\n---\n# A\n\nBody')).toBe('# A\n\nBody');
		expect(skillBody('# No frontmatter')).toBe('# No frontmatter');
	});

	it('lists folders before files at each level', () => {
		const rows = fileTree([
			file('SKILL.md'),
			file('scripts/build.py'),
			file('references/style.md'),
			file('LICENSE')
		]);
		expect(rows.map((r) => `${'  '.repeat(r.depth)}${r.name}`)).toEqual([
			'references/',
			'  style.md',
			'scripts/',
			'  build.py',
			'LICENSE',
			'SKILL.md'
		]);
		expect(rows.filter((r) => r.file === null).map((r) => r.path)).toEqual([
			'references/',
			'scripts/'
		]);
	});

	it('encodes each path segment but keeps the slashes', () => {
		expect(encodeSkillPath('references/my notes#1.md')).toBe('references/my%20notes%231.md');
	});

	it('matches the server name rule', () => {
		expect(skillNamePattern.test('pdf-report')).toBe(true);
		expect(skillNamePattern.test('PDF')).toBe(false);
		expect(skillNamePattern.test('-x')).toBe(false);
		expect(skillNamePattern.test('a'.repeat(65))).toBe(false);
	});
});
