import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { signIn } from './helpers.ts';

// Spec 26 HD-13: the Gallery tab lists the server's gallery index (tests/fixtures/home-gallery), shows its previews
// through the server, and installs a pack after its preview. The browser never contacts a gallery host.

const headers = { 'X-Otomo-Client': 'web' };

test('home gallery: browse, filter and install a pack without contacting the gallery host', async ({
	page
}, info) => {
	const requested: string[] = [];
	page.on('request', (request) => requested.push(request.url()));
	await page.setViewportSize({ width: 1300, height: 1000 });
	await signIn(page, '/');
	await page.goto('/settings/home');

	await page.getByTestId('home-settings-tab-gallery').click();
	const gallery = page.getByTestId('home-gallery');
	const entries = gallery.getByTestId('home-gallery-entry');
	await expect(entries).toHaveCount(2);
	const aurora = gallery.locator('[data-key="e2e-gallery/aurora"]');
	const future = gallery.locator('[data-key="e2e-gallery/future"]');
	await expect(aurora).toContainText('Gallery fixture · 1.0.0');
	await expect(aurora).toContainText('Designs: Aurora wall');
	await expect(future.getByTestId('home-gallery-unsupported')).toBeVisible();
	await expect(future.getByTestId('home-gallery-install')).toHaveCount(0);

	// The preview image comes from the server's proxy.
	const image = aurora.locator('img');
	await expect(image).toHaveAttribute('src', /\/api\/home\/gallery\/previews\/[0-9a-f]{64}$/);
	await expect
		.poll(() => image.evaluate((img: HTMLImageElement) => img.complete && img.naturalWidth))
		.toBe(320);

	// Search and tags.
	await gallery.getByTestId('home-gallery-search').fill('northern');
	await expect(entries).toHaveCount(1);
	await expect(entries.first()).toHaveAttribute('data-key', 'e2e-gallery/aurora');
	await gallery.getByTestId('home-gallery-search').fill('');
	await expect(entries).toHaveCount(2);
	await gallery.getByRole('button', { name: 'light', exact: true }).click();
	await expect(entries).toHaveCount(1);
	await expect(entries.first()).toHaveAttribute('data-key', 'e2e-gallery/future');
	await gallery.getByRole('button', { name: 'light', exact: true }).click();
	await expect(entries).toHaveCount(2);
	await expectAccessible(page, 'home gallery');

	// Install: the preview comes first, then the pack with the index's SHA-256.
	await aurora.getByTestId('home-gallery-install').click();
	const preview = gallery.getByTestId('pack-import-preview');
	await expect(preview).toContainText('Aurora');
	await expect(preview).toContainText('Aurora wall');
	await page.screenshot({ path: info.outputPath('home-gallery.png') });
	await preview.getByTestId('pack-import-install').click();
	await expect(preview).toHaveCount(0);
	await expect(aurora.getByTestId('home-gallery-installed')).toBeVisible();
	await expect(aurora.getByTestId('home-gallery-install')).toHaveCount(0);

	// The design is available, and the pack names the gallery as its source.
	await page.getByTestId('home-settings-tab-designs').click();
	await expect(
		page.locator('[data-testid="home-design-card"][data-ref="e2e-gallery/aurora#wall"]')
	).toBeVisible();
	const packs = (await (
		await page.request.get('/api/home/packs?limit=100', { headers })
	).json()) as { items: { id: string; key: string }[] };
	const id = packs.items.find((p) => p.key === 'e2e-gallery/aurora')?.id;
	expect(id).toBeTruthy();
	const pack = (await (await page.request.get(`/api/home/packs/${id}`, { headers })).json()) as {
		source: { kind: string; indexUrl: string };
	};
	expect(pack.source).toMatchObject({
		kind: 'gallery',
		indexUrl: 'https://gallery.test/index.json'
	});

	// No request left the browser for a gallery host: the server read the index, the previews and the zip.
	expect(requested.filter((url) => new URL(url).hostname.endsWith('gallery.test'))).toEqual([]);
	expect(requested.some((url) => url.includes('/api/home/gallery/previews/'))).toBe(true);

	const removed = await page.request.delete(`/api/home/packs/${id}`, { headers });
	expect(removed.ok()).toBe(true);
});
