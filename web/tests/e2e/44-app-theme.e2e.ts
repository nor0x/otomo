import type { APIRequestContext } from '@playwright/test';
import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 26 HD-12: a home theme that allows it and passes contrast recolors the whole app, chats included; a theme
// below the contrast minimum is not offered.

const headers = { 'X-Otomo-Client': 'web' };

const ocean = {
	title: 'Ocean e2e',
	scheme: 'dark',
	appWide: true,
	tokens: {
		background: '#0b1d2a',
		foreground: '#e8f4ff',
		surface: '#10293b',
		primary: '#5eead4',
		'primary-foreground': '#04121a',
		'muted-foreground': '#9cb8cc'
	}
};
const fog = {
	title: 'Fog e2e',
	scheme: 'light',
	tokens: { background: '#f4f4f4', foreground: '#c8c8c8' }
};

async function writeLocal(
	request: APIRequestContext,
	files: Record<string, string>
): Promise<void> {
	const list = await request.get('/api/home/packs', { headers });
	const local = ((await list.json()) as { items: { id: string; key: string }[] }).items.find(
		(p) => p.key === 'local/local'
	)!;
	const pack = await request.get(`/api/home/packs/${local.id}`, { headers });
	const saved = await request.put(`/api/home/packs/${local.id}/files`, {
		headers: { ...headers, 'If-Match': pack.headers()['etag'] },
		data: { files }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

async function setAppTheme(request: APIRequestContext, appTheme: string | null): Promise<void> {
	const current = await request.get('/api/preferences/appearance', { headers });
	const { value } = (await current.json()) as { value: Record<string, unknown> };
	const saved = await request.put('/api/preferences/appearance', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: { ...value, appTheme }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

test('app theme: an app-wide theme recolors the chat; a theme failing contrast is not offered', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	await setAppTheme(page.request, null);
	await writeLocal(page.request, {
		'themes/ocean-e2e.json': JSON.stringify(ocean),
		'themes/fog-e2e.json': JSON.stringify(fog)
	});

	await page.goto('/settings/appearance');
	const section = page.getByTestId('app-theme-settings');
	const option = section.locator('[data-ref="local/local#ocean-e2e"]');
	await expect(option).toBeVisible();
	await expect(section.locator('[data-ref="local/local#fog-e2e"]')).toHaveCount(0);
	await option.click();
	await expect(option).toHaveAttribute('aria-pressed', 'true');
	await expect(page.getByTestId('accent-note')).toContainText('Ocean e2e sets the colors');
	await expect(page.getByTestId('theme-mode-note')).toContainText('dark theme');
	await expect(page.locator('html')).toHaveClass(/dark/);
	// Reloaded: without the "Saved" toast, and the theme comes back from the first-paint cache and the server.
	await page.reload();
	await expect(page.getByTestId('accent-note')).toBeVisible();
	await expect(page.locator('html')).toHaveClass(/dark/);
	await expectAccessible(page, 'appearance with an app theme');

	// The chat takes the theme: the page, the composer and the text.
	const agent = await scriptedAgent(page.request, `Theme check ${Date.now()}`, 'layout');
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await expect(composer).toBeVisible();
	const background = () =>
		page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor);
	await expect.poll(background).toBe('rgb(11, 29, 42)');
	await expect
		.poll(() => page.evaluate(() => getComputedStyle(document.documentElement).color))
		.toBe('rgb(232, 244, 255)');
	await expect(page.locator('meta[name="theme-color"]').first()).toHaveAttribute(
		'content',
		'#0b1d2a'
	);
	await page.screenshot({ path: info.outputPath('app-theme-chat.png') });

	// Back to the default theme: the chat changes live.
	await setAppTheme(page.request, null);
	await expect.poll(background).not.toBe('rgb(11, 29, 42)');
});
