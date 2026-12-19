import { describe, expect, it } from 'vitest';
import type { HomeData } from '#lib/api/home.ts';
import data from './conformance/data.json';
import options from './conformance/options.json';
import { createTemplateEngine, parseTemplate, renderTemplate } from './template.ts';

// Spec 26 HD-07: liquidjs renders the conformance fixtures to the HTML that Fluid renders on the server
// (`HomeTemplateConformanceTests` writes and checks the expected files).

const templates = import.meta.glob<string>('./conformance/*.liquid', {
	query: '?raw',
	import: 'default',
	eager: true
});
const expected = import.meta.glob<string>('./conformance/*.html', {
	query: '?raw',
	import: 'default',
	eager: true
});

/** The validator's stand-ins for the locale-dependent filters. */
const engine = createTemplateEngine({
	relativeTime: () => 'a while ago',
	statusLabel: (status) => (status === 'WaitingForInput' ? 'Waiting' : status)
});

function normalize(html: string): string {
	const document = new DOMParser().parseFromString(`<!doctype html><body>${html}`, 'text/html');
	return document.body.innerHTML.trim();
}

describe('template conformance', () => {
	const names = Object.keys(templates).map((path) =>
		path.replace(/^\.\/conformance\/|\.liquid$/g, '')
	);

	it('has fixtures', () => expect(names.length).toBeGreaterThanOrEqual(3));

	for (const name of names) {
		it(`${name}: liquidjs renders what Fluid renders`, () => {
			const template = parseTemplate(engine, templates[`./conformance/${name}.liquid`]);
			const html = renderTemplate(engine, template, data as unknown as HomeData, options);
			expect(normalize(html)).toBe(expected[`./conformance/${name}.html`].trimEnd());
		});
	}
});
