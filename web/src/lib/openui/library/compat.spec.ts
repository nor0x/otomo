import { describe, expect, it } from 'vitest';
import { buildLibrarySpec } from './build.ts';
import { compatibilityProblems, type LibrarySpecFile } from './compat.ts';

/** A deep copy to change. */
const clone = (spec: LibrarySpecFile): LibrarySpecFile => structuredClone(spec);
type Def = { properties: Record<string, unknown>; required?: string[] };
const def = (spec: LibrarySpecFile, name: string) =>
	(spec.schema.$defs as Record<string, Def>)[name];

describe('library compatibility (D75)', () => {
	const base = buildLibrarySpec();

	it('accepts the same spec', () => {
		expect(compatibilityProblems(base, clone(base))).toEqual([]);
	});

	it('accepts an optional argument at the end, a new enum value and a new component', () => {
		const next = clone(base);
		def(next, 'Badge').properties.icon = { type: 'string' };
		(def(next, 'Stack').properties.gap as { enum: string[] }).enum.push('xl');
		next.components.Rating = { signature: 'Rating(value: number)' };
		expect(compatibilityProblems(base, next)).toEqual([]);
	});

	it('refuses a removed component, function, action or query tool', () => {
		const next = clone(base);
		delete next.components.Badge;
		delete next.functions!.Format;
		delete next.actions!.Copy;
		next.tools = next.tools!.filter((t) => t.name !== 'home.usage');
		expect(compatibilityProblems(base, next)).toEqual([
			'component Badge was removed',
			'function @Format was removed',
			'action @Copy was removed',
			'query tool home.usage was removed'
		]);
	});

	it('refuses reordered arguments', () => {
		const next = clone(base);
		const callout = def(next, 'Callout');
		const { text, tone, title } = callout.properties;
		callout.properties = { text, title, tone };
		expect(compatibilityProblems(base, next)).toEqual([
			'Callout: arguments were removed or reordered (text, tone, title → text, title, tone)'
		]);
	});

	it('refuses a new required argument and a narrowed enum', () => {
		const next = clone(base);
		const badge = def(next, 'Badge');
		badge.properties.icon = { type: 'string' };
		badge.required = [...(badge.required ?? []), 'icon'];
		(def(next, 'Stack').properties.gap as { enum: string[] }).enum = ['sm'];
		expect(compatibilityProblems(base, next)).toEqual([
			"Stack: an argument's type was narrowed or became required",
			'Badge: new argument icon is required'
		]);
	});

	it('allows anything once the version is raised', () => {
		const next = clone(base);
		delete next.components.Badge;
		next.version = base.version + 1;
		expect(compatibilityProblems(base, next)).toEqual([]);
	});
});
