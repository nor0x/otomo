import type { APIRequestContext, Locator, Page } from '@playwright/test';
import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { signIn } from './helpers.ts';

// Spec 26 HD-09: customize Room from the home page (a local copy in the editor), add a block, move and resize it,
// save and use the design, reload; restore the version from before the save; the theme editor allows "whole app"
// only at 4.5:1.

const headers = { 'X-Otomo-Client': 'web' };

async function setHome(request: APIRequestContext, designId: string | null): Promise<void> {
	const current = await request.get('/api/preferences/home', { headers });
	const saved = await request.put('/api/preferences/home', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: { designId, phoneDesignId: null, kiosk: { hideRail: false } }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

/** Drags from the middle of `from` by a number of pixels, in steps so the editor sees the moves. */
async function drag(page: Page, from: Locator, dx: number, dy: number, corner = false) {
	const box = (await from.boundingBox())!;
	const x = corner ? box.x + box.width - 3 : box.x + box.width / 2;
	const y = corner ? box.y + box.height - 3 : box.y + box.height / 2;
	await page.mouse.move(x, y);
	await page.mouse.down();
	await page.mouse.move(x + dx, y + dy, { steps: 8 });
	await page.mouse.up();
}

test('home editor: customize Room, move and resize a block, save, use, restore', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1400, height: 1000 });
	await signIn(page, '/');
	await setHome(page.request, null);
	await page.goto('/');

	// Customize on the home page copies Room into the local pack and opens it in the editor.
	await page.getByTestId('home-customize').click();
	await page.getByRole('menuitem', { name: 'Edit this design' }).click();
	await expect(page).toHaveURL(/\/home\/edit\?design=room(-\d+)?$/);
	const name = new URL(page.url()).searchParams.get('design')!;
	const editor = page.getByTestId('home-editor');
	await expect(editor).toHaveAttribute('data-ready', 'true');
	const canvas = page.getByTestId('home-editor-canvas');
	await expect(canvas.getByTestId('home-edit-block')).toHaveCount(2);

	// Add a clock: it lands below Room's blocks, six columns wide and three rows high.
	await page.getByTestId('home-add-block').click();
	await page.getByTestId('home-block-search').fill('clock');
	await page.getByTestId('home-block-picker').locator('[data-type="clock"]').click();
	const clock = canvas.locator('[data-testid="home-edit-block"][data-id="clock"]');
	await expect(clock).toBeVisible();
	await expect(clock).toContainText('6×3');

	// Room's grid: 32 px gaps and 72 px rows.
	const grid = (await canvas.getByTestId('home-grid').boundingBox())!;
	const column = (grid.width + 32) / 12;
	const row = 72 + 32;
	await clock.scrollIntoViewIfNeeded();
	await drag(page, clock.getByTestId('home-edit-move'), column * 6, 0);
	await expect(clock.locator('xpath=..')).toHaveAttribute(
		'style',
		/grid-area: 3 \/ 7 \/ span 3 \/ span 6/
	);
	// The handle shows on a hovered block; on a slow runner the move may still be settling.
	await clock.scrollIntoViewIfNeeded();
	await clock.hover();
	await expect(clock.getByTestId('home-edit-resize')).toBeVisible();
	await drag(page, clock.getByTestId('home-edit-resize'), -column * 3, row, true);
	await expect(clock).toContainText('3×4');
	// Undo and redo the resize.
	await page.getByTestId('home-undo').click();
	await expect(clock).toContainText('6×3');
	await page.getByTestId('home-redo').click();
	await expect(clock).toContainText('3×4');
	await expect(page.getByTestId('home-editor-dirty')).toBeVisible();
	await expect(page.getByTestId('home-validation')).toHaveAttribute('data-valid', 'true');
	await page.screenshot({ path: info.outputPath('grid-editor.png') });
	await expectAccessible(page, 'home editor');

	// Save as a new version, use it, and the home page shows the change after a reload.
	await page.getByTestId('home-editor-note').fill('A clock on the right');
	await page.getByTestId('home-editor-save').click();
	await expect(page.getByText(/Saved as version \d+\./)).toBeVisible();
	await expect(page.getByTestId('home-editor-dirty')).toHaveCount(0);
	await page.getByTestId('home-editor-use').click();
	await expect(page.getByText('Your home page shows this design now.')).toBeVisible();

	await page.goto('/');
	await page.reload();
	const homeClock = page.locator('[data-testid="home-block"][data-block-id="clock"]');
	await expect(homeClock).toBeVisible();
	await expect(homeClock.locator('xpath=..')).toHaveAttribute(
		'style',
		/grid-area: 3 \/ 7 \/ span 4 \/ span 3/
	);

	// History: restoring the copy's version (before the save) brings Room's layout back as a new version.
	await page.goto(`/home/edit?design=${name}&tab=history`);
	const versions = page.getByTestId('home-history-version');
	await expect(versions.first()).toContainText('A clock on the right');
	const saved = Number(await versions.first().getAttribute('data-number'));
	const before = page.locator(`[data-testid="home-history-version"][data-number="${saved - 1}"]`);
	await expect(before).toContainText(/Copied otomo\/otomo#room/);
	await before.getByTestId('home-history-restore').click();
	await expect(page.getByText(`Restored version ${saved - 1} as a new version.`)).toBeVisible();
	await expect(versions.first()).toContainText(`Restored version ${saved - 1}`);

	await page.goto('/');
	await expect(page.locator('[data-testid="home-block"][data-block-id="room"]')).toBeVisible();
	await expect(homeClock).toHaveCount(0);

	await setHome(page.request, null);
});

test('theme editor: "whole app" needs 4.5:1 contrast', async ({ page }, info) => {
	await page.setViewportSize({ width: 1400, height: 1000 });
	await signIn(page, '/settings/home');
	await page.getByTestId('home-settings-tab-themes').click();
	const title = `E2E contrast ${Date.now() % 100000}`;
	await page.getByLabel('New theme').fill(title);
	await page.getByTestId('home-new-theme').click();
	await expect(page).toHaveURL(/\/home\/edit\?theme=e2e-contrast-\d+$/);
	await expect(page.getByTestId('home-editor')).toHaveAttribute('data-ready', 'true');

	const appWide = page.getByTestId('home-theme-app-wide');
	await expect(appWide).toBeEnabled();

	// Grey text on white: 2.85:1.
	await page.locator('#token-foreground').fill('#999999');
	await page.locator('#token-foreground').press('Tab');
	await page.locator('#token-background').fill('#ffffff');
	await page.locator('#token-background').press('Tab');
	await expect(appWide).toBeDisabled();
	await expect(page.getByTestId('home-theme-app-wide-reason')).toContainText(
		'foreground / background'
	);
	await expect(
		page.getByTestId('home-theme-contrast').locator('[data-pass="false"]').first()
	).toContainText('2.85:1');
	// The live preview shows Room with the draft theme.
	const preview = page.getByTestId('home-editor-preview');
	await expect(preview.getByTestId('home-grid')).toBeVisible();
	await expect(preview.locator('.home-surface').first()).toHaveCSS('color', 'rgb(153, 153, 153)');
	await page.screenshot({ path: info.outputPath('theme-editor-low-contrast.png') });

	// Near-black passes, and the theme may be offered for the whole app.
	await page.locator('#token-foreground').fill('#111111');
	await page.locator('#token-foreground').press('Tab');
	await expect(appWide).toBeEnabled();
	await appWide.check();
	await page.getByTestId('home-editor-save').click();
	await expect(page.getByText(/Saved as version \d+\./)).toBeVisible();
	await expect(page.getByTestId('home-validation')).toHaveAttribute('data-valid', '');
});

test('code editor: live preview, validation jumping to the line, settings and kiosk', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1400, height: 1000 });
	await signIn(page, '/');
	const name = `e2e-code-${Date.now() % 100000}`;
	const list = await page.request.get('/api/home/packs', { headers });
	const { items } = (await list.json()) as { items: { id: string; key: string }[] };
	const local = items.find((p) => p.key === 'local/local')!;
	const pack = await page.request.get(`/api/home/packs/${local.id}`, { headers });
	const written = await page.request.put(`/api/home/packs/${local.id}/files`, {
		headers: { ...headers, 'If-Match': pack.headers()['etag'] },
		data: {
			files: {
				[`designs/${name}.json`]: JSON.stringify({
					title: 'Code test',
					layout: { kind: 'template', template: `designs/${name}.liquid` }
				}),
				[`designs/${name}.liquid`]: '<h1 class="hello">Hello {{ user.name }}</h1>\n'
			},
			changeNote: 'e2e'
		}
	});
	expect(written.ok(), await written.text()).toBe(true);

	// A template design opens in the Code tab with its template, and the preview renders it.
	await page.goto(`/home/edit?design=${name}`);
	await expect(page.getByTestId('home-editor')).toHaveAttribute('data-ready', 'true');
	await expect(page.getByTestId('home-editor-tab-code')).toHaveAttribute('aria-selected', 'true');
	const code = page.getByTestId('home-code-editor').locator('.cm-content');
	await expect(code).toContainText('Hello {{ user.name }}');
	const preview = page.getByTestId('home-editor-preview');
	await expect(preview.locator('h1')).toContainText('Hello');

	// Typing changes the draft: the preview follows, and the validation panel lists what is removed.
	await code.click();
	await page.keyboard.press('ControlOrMeta+End');
	await page.keyboard.type('<p>Second</p>\n<iframe src="https://example.com"></iframe>');
	await expect(preview.getByText('Second')).toBeVisible();
	await expect(preview.locator('iframe')).toHaveCount(0);
	const removed = page.getByTestId('home-validation').locator('[data-kind="removed"]');
	await expect(removed.first()).toContainText(`designs/${name}.liquid:3`);
	await page.screenshot({ path: info.outputPath('code-editor.png') });

	// Jumping to the problem moves the cursor to its line.
	await page.keyboard.press('ControlOrMeta+Home');
	await removed.first().click();
	await expect(page.locator('.cm-activeLine')).toContainText('<iframe');

	await page.getByTestId('home-editor-save').click();
	await expect(page.getByText(/Saved as version \d+\./)).toBeVisible();

	// Settings → Home lists the design with Use, Preview and Edit.
	await page.goto('/settings/home');
	const card = page.locator(`[data-testid="home-design-card"][data-ref="local/local#${name}"]`);
	await expect(card).toBeVisible();
	await expect(card.getByTestId('home-design-customize')).toHaveText(/Edit/);
	await expect(
		page.locator('[data-testid="home-design-card"][data-ref="otomo/otomo#room"]')
	).toContainText('In use');
	await page.screenshot({ path: info.outputPath('settings-home.png') });
	await expectAccessible(page, 'settings home');

	// Kiosk mode: the home page alone, with the connection overlay; Esc leaves it.
	await page.goto('/?kiosk');
	await expect(page.getByTestId('kiosk-overlay')).toBeVisible();
	await expect(page.getByTestId('rail')).toBeHidden();
	await expect(page.getByTestId('home-customize')).toHaveCount(0);
	await page.keyboard.press('Escape');
	await expect(page).toHaveURL(/\/$/);
	await expect(page.getByTestId('rail')).toBeVisible();
	await expect(page.getByTestId('kiosk-overlay')).toHaveCount(0);
});
