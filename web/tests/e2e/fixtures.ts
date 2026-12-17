import { test as base, expect, type BrowserContext } from '@playwright/test';

// Every e2e test runs with the server's Content-Security-Policy (spec 22 DP-09) and fails on any violation: a
// `securitypolicyviolation` event in a page or frame, or a CSP error the browser logs (workers report only there).
// The check is on the context, so it covers every page a test opens in it.

export type { APIRequestContext, Locator, Page } from '@playwright/test';
export { expect };

export async function watchCsp(context: BrowserContext, violations: string[]): Promise<void> {
	await context.exposeBinding('__otomoCspViolation', (_source, violation: string) => {
		violations.push(violation);
	});
	await context.addInitScript(() => {
		document.addEventListener(
			'securitypolicyviolation',
			(e) => {
				const report = (window as unknown as { __otomoCspViolation?: (v: string) => void })
					.__otomoCspViolation;
				report?.(
					`${e.effectiveDirective} blocked ${e.blockedURI || 'inline'} in ${e.documentURI}` +
						(e.sourceFile ? ` (${e.sourceFile}:${e.lineNumber})` : '') +
						(e.sample ? ` sample: ${e.sample}` : '')
				);
			},
			true
		);
	});
	context.on('console', (message) => {
		if (message.type() === 'error' && /content security policy/i.test(message.text())) {
			violations.push(message.text());
		}
	});
}

export const test = base.extend({
	context: async ({ context }, use) => {
		const violations: string[] = [];
		await watchCsp(context, violations);
		await use(context);
		expect([...new Set(violations)], 'Content-Security-Policy violations').toEqual([]);
	}
});
