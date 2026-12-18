import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { expect, test, watchCsp } from './fixtures.ts';
import { owner } from './helpers.ts';

// Spec 19 UI-14 and D55: the SPA is installable. Lighthouse has no PWA audit any more (since version 12); its
// former `installable-manifest` audit was Chromium's own installability check, which this test asks for directly
// over the DevTools protocol (`Page.getInstallabilityErrors`). Chromium reports `in-incognito` for every private
// context, so the check runs in a persistent headless profile of the full Chromium build in a temporary folder.

test('the manifest and its icons are served', async ({ request }) => {
	const manifest = await request.get('/manifest.webmanifest');
	expect(manifest.status()).toBe(200);
	expect(manifest.headers()['content-type']).toMatch(/^application\/manifest\+json/);
	const body = (await manifest.json()) as { icons: { src: string; type: string }[] };
	for (const icon of [...body.icons, { src: '/icons/apple-touch-icon.png', type: 'image/png' }]) {
		const response = await request.get(icon.src);
		expect(response.status(), icon.src).toBe(200);
		expect(response.headers()['content-type']).toBe(icon.type);
	}
	const page = await request.get('/login');
	expect(page.headers()['content-security-policy']).toContain("manifest-src 'self'");
	expect(await page.text()).toContain('<link rel="manifest" href="/manifest.webmanifest" />');
});

test('Chromium finds the app installable, and no service worker runs until push is turned on', async ({
	playwright,
	baseURL
}) => {
	const profile = mkdtempSync(join(tmpdir(), 'otomo-pwa-'));
	const context = await playwright.chromium.launchPersistentContext(profile, {
		channel: 'chromium',
		headless: true,
		baseURL
	});
	const violations: string[] = [];
	try {
		await watchCsp(context, violations);
		const page = context.pages()[0] ?? (await context.newPage());
		const cdp = await context.newCDPSession(page);
		const installability = async () => {
			// The manifest is fetched after the page loads; until then Chromium may report it missing.
			let errors: { errorId: string }[] = [];
			await expect
				.poll(async () => {
					errors = (await cdp.send('Page.getInstallabilityErrors')).installabilityErrors;
					return errors.map((e) => e.errorId);
				})
				.toEqual([]);
			return errors;
		};

		await page.goto('/login');
		await expect(page.getByLabel('Email')).toBeVisible();
		expect(await installability()).toEqual([]);

		await page.getByLabel('Email').fill(owner.email);
		await page.getByLabel('Password').fill(owner.password);
		await page.getByRole('button', { name: 'Sign in' }).click();
		await expect(page).toHaveURL(/\/$/);
		expect(await installability()).toEqual([]);

		const manifest = await cdp.send('Page.getAppManifest');
		expect(manifest.errors).toEqual([]);

		// The worker is push-only and registered by turning push on (spec 15), never by loading a page.
		const registrations = await page.evaluate(
			async () => (await navigator.serviceWorker.getRegistrations()).length
		);
		expect(registrations).toBe(0);
	} finally {
		await context.close();
		rmSync(profile, { recursive: true, force: true });
	}
	expect([...new Set(violations)], 'Content-Security-Policy violations').toEqual([]);
});
