import { describe, expect, it } from 'vitest';
import { entryFile, fence, fileTree, isTextMime, languageOf, resolveRelative } from './files.ts';

const file = (path: string) => ({ path, mimeType: 'text/plain', sizeBytes: 1 });

describe('languageOf', () => {
	it('maps extensions and well-known names', () => {
		expect(languageOf('src/App.svelte')).toBe('svelte');
		expect(languageOf('a/b/script.mjs')).toBe('javascript');
		expect(languageOf('ci.yml')).toBe('yaml');
		expect(languageOf('Dockerfile')).toBe('dockerfile');
		expect(languageOf('README')).toBe('text');
	});
});

describe('fence', () => {
	it('cannot be closed by the code inside it', () => {
		const code = 'before\n````\nnot the end\n';
		const fenced = fence(code, 'md');
		expect(fenced.startsWith('`````md\n')).toBe(true);
		expect(fenced.endsWith('\n`````\n')).toBe(true);
	});

	it('drops a language that could break out of the info string', () => {
		expect(fence('x', 'js onerror=1')).toBe('```text\nx\n```\n');
	});
});

describe('fileTree', () => {
	it('nests folders and sorts folders first', () => {
		const tree = fileTree([file('b.txt'), file('src/z.ts'), file('src/lib/a.ts'), file('a.txt')]);
		expect(tree.map((n) => n.name)).toEqual(['src', 'a.txt', 'b.txt']);
		expect(tree[0].children.map((n) => n.name)).toEqual(['lib', 'z.ts']);
		expect(tree[0].children[0].children[0].path).toBe('src/lib/a.ts');
	});
});

describe('resolveRelative', () => {
	it('resolves inside the version', () => {
		expect(resolveRelative('charts/sales.vl.json', 'data/q1.csv')).toBe('charts/data/q1.csv');
		expect(resolveRelative('charts/sales.vl.json', '../data.csv?x=1')).toBe('data.csv');
		expect(resolveRelative('index.html', './style.css')).toBe('style.css');
	});

	it('refuses URLs, absolute paths and escapes', () => {
		for (const ref of [
			'https://evil.example/x.csv',
			'//evil.example/x.csv',
			'/etc/passwd',
			'javascript:alert(1)',
			'data:text/csv,a',
			'../../x.csv',
			'..',
			''
		]) {
			expect(resolveRelative('charts/a.json', ref), ref).toBeNull();
		}
	});
});

describe('entryFile and isTextMime', () => {
	it('finds the entry, else the first file', () => {
		expect(entryFile([file('a'), file('b')], 'b')?.path).toBe('b');
		expect(entryFile([file('a'), file('b')], 'c')?.path).toBe('a');
	});

	it('knows text types', () => {
		expect(isTextMime('text/csv; charset=utf-8')).toBe(true);
		expect(isTextMime('application/geo+json')).toBe(true);
		expect(isTextMime('image/png')).toBe(false);
	});
});
