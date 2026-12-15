import { expect, test, watchCsp } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 22 DP-09: the SPA is served with its Content-Security-Policy and the security headers, and the CSP check every
// e2e test runs (fixtures.ts) really notices a violation.

test('the SPA is served with the CSP and security headers', async ({ page }) => {
	const response = await page.goto('/login');
	const headers = response!.headers();
	const csp = headers['content-security-policy'];
	expect(csp).toContain("default-src 'self'");
	expect(csp).toMatch(/script-src 'self' 'sha256-[A-Za-z0-9+/=]+'/);
	expect(csp).toContain("object-src 'none'");
	expect(csp).toContain("frame-ancestors 'none'");
	expect(csp).not.toContain('unsafe-eval');
	expect(headers['x-content-type-options']).toBe('nosniff');
	expect(headers['referrer-policy']).toBe('same-origin');
	expect(headers['permissions-policy']).toContain('camera=()');
	// The page works: SvelteKit's inline bootstrap ran under the policy.
	await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible();
});

test('the CSP check notices a blocked inline script', async ({ browser }) => {
	// Its own context, outside the fixture that fails tests on violations.
	const context = await browser.newContext();
	const violations: string[] = [];
	await watchCsp(context, violations);
	const page = await context.newPage();
	await page.goto('/login');
	await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible();
	await page.evaluate(() => {
		const script = document.createElement('script');
		script.textContent = 'window.__injected = true;';
		document.body.append(script);
	});
	await expect.poll(() => violations.length).toBeGreaterThan(0);
	expect(
		await page.evaluate(() => (window as unknown as { __injected?: boolean }).__injected)
	).toBe(undefined);
	await context.close();
});

test('code, math and diagrams render under the CSP', async ({ page }) => {
	// Shiki (JavaScript regex engine, no WebAssembly), KaTeX and Mermaid in a chat answer; the fixture fails the test on
	// any violation. The Fake provider's `echo` model repeats the message. The diagram avoids `-->`: the sanitizer drops
	// attributes containing it, so such diagrams do not render at all yet (a markdown bug, not the CSP).
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'CSP echo', 'echo');
	await page.goto(`/agents/${agent.id}`);
	await page
		.getByLabel('Message', { exact: true })
		.fill(
			'Render this:\n\n```ts\nconst answer: number = 42;\n```\n\n$$a^2 + b^2 = c^2$$\n\n```mermaid\ngraph TD; A --- B\n```'
		);
	await page.getByLabel('Message', { exact: true }).press('Enter');
	const answer = page.getByTestId('assistant-message');
	await expect(answer.locator('.shiki')).toBeVisible();
	await expect(answer.locator('.md-math .katex').first()).toBeVisible();
	await expect(answer.locator('.md-mermaid svg')).toBeVisible();
});
