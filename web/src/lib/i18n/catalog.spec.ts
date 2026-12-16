import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { catalogs, type Catalog } from './locale.ts';

// Checks of the text catalogs (spec 19 §6.6, UI-14), so a translation can be added without surprises.

const en: Catalog = catalogs.en;
const pluralCategories = ['zero', 'one', 'two', 'few', 'many', 'other'];

/** The `{name}` placeholders of a text; `{{name}}` is literal template syntax shown to the user, not a placeholder. */
function placeholders(text: string): string[] {
	return [...text.replace(/\{\{[\w.\s]+\}\}/g, '').matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
}

describe('the English catalog', () => {
	it('has only well-formed placeholders', () => {
		// A brace next to a word that is not part of `{name}` or `{{name}}` is a broken placeholder (`{name`,
		// `name}`); other braces are literal text, such as a JSON example.
		const broken = Object.entries(en).filter(([, text]) =>
			/\{\w|\w\}/.test(text.replace(/\{\{[\w.\s]+\}\}/g, '').replace(/\{\w+\}/g, ''))
		);
		expect(broken).toEqual([]);
	});

	it('has complete plural groups', () => {
		const problems: string[] = [];
		const groups = new Map<string, string[]>();
		for (const key of Object.keys(en)) {
			const [base, form, extra] = key.split('#');
			if (form === undefined) continue;
			if (extra !== undefined || !pluralCategories.includes(form))
				problems.push(`${key}: unknown form`);
			groups.set(base, [...(groups.get(base) ?? []), form]);
		}
		for (const [base, forms] of groups) {
			if (!forms.includes('other')) problems.push(`${base}: no #other form`);
			if (base in en) problems.push(`${base}: also a plain key`);
			const expected = placeholders(en[`${base}#other`] ?? '');
			for (const form of forms) {
				if (placeholders(en[`${base}#${form}`]).join() !== expected.join())
					problems.push(`${base}#${form}: placeholders differ from #other`);
			}
			if (!expected.includes('count')) problems.push(`${base}: plural text without {count}`);
		}
		expect(problems).toEqual([]);
	});
});

describe('every other catalog', () => {
	it('has only keys of en.json, with the same placeholders', () => {
		const problems: string[] = [];
		const base = (key: string) => key.split('#')[0];
		const englishBases = new Set(Object.keys(en).map(base));
		for (const [locale, catalog] of Object.entries(catalogs)) {
			if (locale === 'en') continue;
			for (const [key, text] of Object.entries(catalog)) {
				if (!englishBases.has(base(key))) {
					problems.push(`${locale}: ${key} is not in en.json`);
					continue;
				}
				const english = en[key] ?? en[`${base(key)}#other`] ?? '';
				if (placeholders(text).join() !== placeholders(english).join())
					problems.push(`${locale}: ${key} has other placeholders than en.json`);
			}
		}
		expect(problems).toEqual([]);
	});
});

describe('the components', () => {
	const src = fileURLToPath(new URL('../..', import.meta.url));

	function svelteFiles(dir: string): string[] {
		return readdirSync(dir).flatMap((name) => {
			const path = join(dir, name);
			if (statSync(path).isDirectory()) return name === 'dev' ? [] : svelteFiles(path);
			return name.endsWith('.svelte') ? [path] : [];
		});
	}

	it('pass labels for assistive technology through t()', () => {
		// Literal text in these attributes would bypass translation; values in {…} are fine.
		const literal =
			/\s(aria-label|aria-description|aria-placeholder|aria-roledescription|title|alt)="([^"{]*[A-Za-z][^"{]*)"/g;
		const found = svelteFiles(src).flatMap((file) =>
			[...readFileSync(file, 'utf8').matchAll(literal)].map(
				(m) => `${relative(src, file)}: ${m[1]}="${m[2]}"`
			)
		);
		expect(found).toEqual([]);
	});
});
