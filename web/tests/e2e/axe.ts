import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { expect, test, type Page } from '@playwright/test';

// The accessibility check of spec 19 UI-14 (D55): axe-core in the page, WCAG 2.0, 2.1 and 2.2 at levels A and AA.
// Serious and critical violations fail the test; moderate and minor ones are listed in the report.
//
// axe is loaded with `page.evaluate`, which the page's Content-Security-Policy does not apply to. An inserted
// <script> (`addScriptTag`) would be an inline script, which the policy blocks and fixtures.ts reports.

const axeSource = readFileSync(
	createRequire(import.meta.url).resolve('axe-core/axe.min.js'),
	'utf8'
);

const tags = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'];
const failing = new Set(['serious', 'critical']);

interface AxeNode {
	target: unknown[];
	failureSummary?: string;
}
interface AxeViolation {
	id: string;
	impact: string | null;
	help: string;
	helpUrl: string;
	nodes: AxeNode[];
}

/** Runs axe on the page as it is now and fails on serious or critical violations. */
export async function expectAccessible(page: Page, name: string): Promise<void> {
	await page.evaluate(`${axeSource}\n;void 0`);
	const violations = await page.evaluate(async (runTags: string[]) => {
		const axe = (window as unknown as { axe: { run: (...a: unknown[]) => Promise<unknown> } }).axe;
		const result = (await axe.run(document, {
			runOnly: { type: 'tag', values: runTags },
			resultTypes: ['violations']
		})) as { violations: unknown[] };
		return JSON.parse(JSON.stringify(result.violations)) as unknown[];
	}, tags);

	const describe = (v: AxeViolation) =>
		`${v.impact} ${v.id}: ${v.help} (${v.helpUrl})\n` +
		v.nodes
			.slice(0, 5)
			.map((n) => `    ${JSON.stringify(n.target)} ${n.failureSummary?.replace(/\s+/g, ' ') ?? ''}`)
			.join('\n');

	const all = violations as AxeViolation[];
	for (const v of all.filter((v) => !failing.has(v.impact ?? ''))) {
		test.info().annotations.push({ type: `axe (${name})`, description: describe(v) });
	}
	const serious = all.filter((v) => failing.has(v.impact ?? '')).map(describe);
	expect.soft(serious, `serious or critical axe violations on ${name}`).toEqual([]);
}
