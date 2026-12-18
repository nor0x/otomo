import { expect, test } from './fixtures.ts';
import { signIn } from './helpers.ts';

// Spec 25 SU-03, SU-04, SU-05: a new server build in an open tab, API compatibility and the server update notice.
// The e2e server reads the mock provider's releases list (scripts/e2e-server.sh), where nothing is newer than a dev
// build, so the "available" state is routed in the browser and no banner leaks into other tests.

const available = (current: string) => ({
	status: 'available',
	currentVersion: current,
	latestVersion: '99.0.0',
	releaseUrl: 'https://github.com/nor0x/otomo/releases/tag/v99.0.0',
	publishedAt: '2026-12-01T10:00:00Z',
	checkedAt: '2026-12-18T12:00:00Z',
	deployment: 'container'
});

test('server updates: check now through the releases list, then the banner and its Later', async ({
	page
}) => {
	await signIn(page, '/settings/about');

	// A real check against the mock's list: only a draft and a prerelease are newer, so the server is up to date.
	await page.getByTestId('server-update-check').click();
	await expect(page.getByTestId('server-update-status')).toHaveAttribute('data-status', 'upToDate');
	await expect(page.getByTestId('server-update-status')).toContainText('the latest version');
	await expect(page.getByTestId('server-update-banner')).toHaveCount(0);

	// An available update (routed): the banner, How to update, and Later until a newer version appears.
	const state = (await (await page.request.get('/api/server-update')).json()) as {
		currentVersion: string;
	};
	await page.route('**/api/server-update', (route) =>
		route.fulfill({ json: available(state.currentVersion) })
	);
	await page.goto('/');
	const banner = page.getByTestId('server-update-banner');
	await expect(banner).toContainText('otomo 99.0.0 is available for this server.');
	await page.getByTestId('server-update-banner-how').click();
	await expect(page).toHaveURL(/\/settings\/about$/);
	await expect(page.getByTestId('server-update-command')).toHaveText(
		'docker compose pull && docker compose up -d'
	);
	await page.getByTestId('server-update-banner-later').click();
	await expect(banner).toHaveCount(0);
	await page.reload();
	await expect(page.getByTestId('server-update')).toBeVisible();
	await expect(banner).toHaveCount(0);
	expect(await page.evaluate(() => localStorage.getItem('otomo.serverUpdate.dismissed'))).toBe(
		'99.0.0'
	);
});

test('new build: the banner, and the next navigation loads the new build', async ({ page }) => {
	await signIn(page, '/');
	await page.route('**/_app/version.json', (route) =>
		route.fulfill({ json: { version: 'a-newer-build' }, headers: { 'cache-control': 'no-cache' } })
	);
	// SvelteKit checks when the window gets the focus (and every 15 minutes).
	await page.evaluate(() => window.dispatchEvent(new Event('focus')));
	await expect(page.getByTestId('new-build-banner')).toContainText(
		'otomo was updated on the server.'
	);
	// At most one banner: the new build wins over the server update notice.
	await expect(page.getByTestId('server-update-banner')).toHaveCount(0);

	// A client navigation becomes a full page load: the marker on the old window is gone.
	await page.evaluate(() => ((window as unknown as { oldBuild: boolean }).oldBuild = true));
	await page.unroute('**/_app/version.json');
	await page.getByRole('link', { name: 'Settings' }).first().click();
	await expect(page).toHaveURL(/\/settings/);
	await expect
		.poll(() =>
			page.evaluate(() => (window as unknown as { oldBuild?: boolean }).oldBuild ?? false)
		)
		.toBe(false);
	await expect(page.getByTestId('new-build-banner')).toHaveCount(0);
});

test('compatibility: a server that needs a newer app sends every route to /incompatible', async ({
	page
}) => {
	await signIn(page, '/');
	await page.route('**/api/meta', async (route) => {
		const response = await route.fetch();
		const meta = (await response.json()) as Record<string, unknown>;
		await route.fulfill({ response, json: { ...meta, apiVersion: 99, minClientApiVersion: 99 } });
	});
	await page.goto('/agents');
	await expect(page).toHaveURL(/\/incompatible$/);
	const card = page.getByTestId('incompatible');
	await expect(card).toHaveAttribute('data-compat', 'appTooOld');
	await expect(page.getByTestId('incompatible-body')).toContainText('newer otomo');
	await expect(page.getByTestId('incompatible-versions')).toContainText('API 99');
	await expect(page.getByTestId('incompatible-reload')).toBeVisible();

	// Fixed (the page was reloaded with a fitting server): /incompatible leads back into the app.
	await page.unroute('**/api/meta');
	await page.getByTestId('incompatible-reload').click();
	await expect(page).not.toHaveURL(/\/incompatible$/);
});
