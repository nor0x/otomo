import { readFile } from 'node:fs/promises';
import { extname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { expectAccessible } from './axe.ts';
import { expect, test, type Locator } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 23 AF-01: 30 living and 30 static avatars (each face three times) render under the SPA's
// Content-Security-Policy with no violation, and the page passes axe. The gallery is a test page built apart from
// the SPA (`npm run build:avatar-gallery`, done by e2e-server.sh); it is served here on the server's origin with
// the header the server sends for the SPA.

const gallery = fileURLToPath(new URL('../../build-dev/avatar-gallery/', import.meta.url));
const types: Record<string, string> = {
	'.html': 'text/html; charset=utf-8',
	'.js': 'text/javascript; charset=utf-8',
	'.css': 'text/css; charset=utf-8'
};

test('avatars: living and static avatars under the CSP', async ({ page }, info) => {
	const spa = await page.request.get('/');
	const csp = spa.headers()['content-security-policy'];
	expect(csp, 'the SPA is served with a CSP').toContain("style-src 'self' 'unsafe-inline'");

	await page.route('**/_test/avatar-gallery/**', async (route) => {
		const path = new URL(route.request().url()).pathname.replace('/_test/avatar-gallery/', '');
		const file = join(gallery, path === '' ? 'index.html' : path);
		await route.fulfill({
			status: 200,
			headers: {
				'content-type': types[extname(file)] ?? 'application/octet-stream',
				'content-security-policy': csp
			},
			body: await readFile(file)
		});
	});

	await page.goto('/_test/avatar-gallery/');
	await expect(page.locator('body')).toHaveAttribute('data-status', 'ready');

	const living = page.getByTestId('living').locator('[data-avatar="live"]');
	const still = page.getByTestId('static').locator('img[data-avatar="static"]');
	await expect(living).toHaveCount(30);
	await expect(still).toHaveCount(30);
	// Every living avatar has its own <svg>, hidden from assistive technology.
	await expect(page.getByTestId('living').locator('svg[aria-hidden="true"]')).toHaveCount(30);
	await expect(page.getByTestId('living').locator('svg:not([aria-hidden="true"])')).toHaveCount(0);
	// Every static avatar is a loaded data: image.
	const loaded = await still.evaluateAll((images) =>
		(images as HTMLImageElement[]).map(
			(img) => img.complete && img.naturalWidth > 0 && img.src.startsWith('data:image/svg+xml')
		)
	);
	expect(loaded).toEqual(Array(30).fill(true));
	await expect(page.getByRole('img', { name: 'Gallery agent' })).toBeVisible();

	// Let them animate for a moment: avatomo's style writes must not trip the policy either.
	await page.mouse.move(200, 200);
	await page.mouse.move(600, 300, { steps: 5 });
	await page.getByTestId('living').locator('svg').first().click();
	await page.waitForTimeout(500);

	await page.screenshot({ path: info.outputPath('avatars.png'), fullPage: true });
	await expectAccessible(page, 'avatar gallery');
});

// Spec 23 AF-02: the seed, not the name, is the identity. An agent keeps its face after a rename and a reload.
test('avatars: an agent keeps its face after a rename', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Face keeper', 'echo');
	const face = (root: Locator) =>
		root.locator(`[data-avatar][data-seed]`).first().getAttribute('data-seed');

	await page.goto(`/agents/${agent.id}/settings`);
	const look = page.getByTestId('agent-look');
	const before = await face(look);
	expect(before).toBe(agent.id.replaceAll('-', ''));
	const src = await page.locator('nav [data-avatar="static"]').first().getAttribute('src');

	await page.getByLabel('Name').fill('Face keeper renamed');
	await page.getByLabel('Slug').fill('face-keeper-renamed');
	await page.getByTestId('save-bar').getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();

	await page.reload();
	await expect(page.getByLabel('Name')).toHaveValue('Face keeper renamed');
	expect(await face(page.getByTestId('agent-look'))).toBe(before);
	await expect(page.locator('nav [data-avatar="static"]').first()).toHaveAttribute('src', src!);

	await page.goto('/agents');
	await expect(
		page.locator(`[data-avatar][data-seed="${before}"]`).first(),
		'the agents list draws the same face'
	).toBeVisible();
});
