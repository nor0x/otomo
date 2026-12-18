import type { APIRequestContext } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { signIn } from './helpers.ts';

// Spec 26 HD-05: the home page renders the design of the `home` preference in the home surface. A design's
// `position: fixed` stays inside the surface; a design that cannot be shown falls back to Room with a banner; safe
// mode (`?safe`, Ctrl/Cmd+Shift+H) shows Room without asking the server for the design; `?preview` shows any design.

const headers = { 'X-Otomo-Client': 'web' };

async function setHome(request: APIRequestContext, designId: string | null): Promise<void> {
	const current = await request.get('/api/preferences/home', { headers });
	expect(current.ok()).toBe(true);
	const saved = await request.put('/api/preferences/home', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: { designId, phoneDesignId: null, kiosk: { hideRail: false } }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

async function writeLocal(
	request: APIRequestContext,
	files: Record<string, string>
): Promise<void> {
	const list = await request.get('/api/home/packs', { headers });
	const { items } = (await list.json()) as { items: { id: string; key: string }[] };
	const local = items.find((p) => p.key === 'local/local')!;
	const pack = await request.get(`/api/home/packs/${local.id}`, { headers });
	const written = await request.put(`/api/home/packs/${local.id}/files`, {
		headers: { ...headers, 'If-Match': pack.headers()['etag'] },
		data: { files, changeNote: 'e2e' }
	});
	expect(written.ok(), await written.text()).toBe(true);
}

test('home designs: the surface, fixed elements, fallback, safe mode and preview', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	await writeLocal(page.request, {
		'themes/e2e-neon.json': JSON.stringify({
			title: 'E2E neon',
			scheme: 'dark',
			tokens: { background: '#120428', foreground: '#f8e9ff', primary: '#ff2bd6' },
			css: 'themes/e2e-neon.css'
		}),
		// Tries to cover the whole window from the top-left corner.
		'themes/e2e-neon.css':
			'[data-block-id="room"] { position: fixed; top: 0; left: 0; z-index: 9999; } body { outline: 1px solid red; }',
		'designs/e2e-wall.json': JSON.stringify({
			title: 'E2E wall',
			theme: 'e2e-neon',
			layout: {
				kind: 'grid',
				blocks: [{ id: 'room', type: 'room', x: 0, y: 0, w: 12, h: 'auto', frame: 'none' }]
			}
		})
	});

	try {
		await setHome(page.request, 'local/local#e2e-wall');
		await page.goto('/');
		const surface = page.getByTestId('home-surface');
		await expect(page.getByTestId('greeting')).toBeVisible();
		await expect(surface).toHaveAttribute('data-home-scheme', 'dark');
		await expect(surface).toHaveCSS('background-color', 'rgb(18, 4, 40)');

		// The fixed block is placed relative to the surface, right of the rail, not at the window's corner.
		const box = (await surface.boundingBox())!;
		const block = (await page.locator('[data-block-id="room"]').boundingBox())!;
		expect(box.x).toBeGreaterThan(0);
		expect(block.x).toBeGreaterThanOrEqual(box.x);
		expect(block.y).toBeGreaterThanOrEqual(box.y);
		await expect(page.getByRole('navigation').first()).toBeVisible();

		// A design that cannot be shown: Room with a banner.
		await setHome(page.request, 'local/local#e2e-missing');
		await page.goto('/');
		await expect(page.getByTestId('home-fallback')).toContainText('could not be shown');
		await expect(page.getByTestId('greeting')).toBeVisible();

		// Safe mode does not even ask for the design.
		const resolves: string[] = [];
		page.on('request', (request) => {
			if (request.url().includes('/api/home/designs/resolve')) resolves.push(request.url());
		});
		await page.goto('/?safe');
		await expect(page.getByTestId('home-safe-bar')).toBeVisible();
		await expect(page.getByTestId('greeting')).toBeVisible();
		await expect(page.getByTestId('home-fallback')).toHaveCount(0);
		expect(resolves).toEqual([]);

		// Ctrl+Shift+H: safe mode for the tab, and again to leave it.
		await setHome(page.request, 'local/local#e2e-wall');
		await page.goto('/');
		await expect(page.getByTestId('home-surface')).toHaveAttribute('data-home-scheme', 'dark');
		await page.keyboard.press('ControlOrMeta+Shift+H');
		await expect(page.getByTestId('home-safe-bar')).toBeVisible();
		await expect(page.getByTestId('home-surface')).not.toHaveAttribute('data-home-scheme', 'dark');
		await page.keyboard.press('ControlOrMeta+Shift+H');
		await expect(page.getByTestId('home-safe-bar')).toHaveCount(0);

		// Preview any design without choosing it.
		await setHome(page.request, null);
		await page.goto('/?preview=local/local%23e2e-wall');
		await expect(page.getByTestId('home-preview-bar')).toContainText('E2E wall');
		await expect(page.getByTestId('home-surface')).toHaveAttribute('data-home-scheme', 'dark');
		await page.getByRole('button', { name: 'Use this design' }).click();
		await expect(page).toHaveURL(/\/$/);
		await expect(page.getByTestId('home-preview-bar')).toHaveCount(0);
		await expect(page.getByTestId('home-surface')).toHaveAttribute('data-home-scheme', 'dark');
	} finally {
		await setHome(page.request, null);
	}
});
