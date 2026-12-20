import { expectAccessible } from './axe.ts';
import { expect, test, type Page } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 27 OU-10: no serious or critical axe violations (D55) on a UI that uses every component of the otomo library
// (script tests/e2e/scripts/openui-gallery.json, kept complete by src/lib/openui/gallery.spec.ts), in the light and
// the dark theme.

async function setTheme(page: Page, theme: 'light' | 'dark') {
	await page.goto('/settings/appearance');
	await page.getByTestId(`theme-${theme}`).click();
	if (theme === 'dark') await expect(page.locator('html')).toHaveClass(/dark/);
	else await expect(page.locator('html')).not.toHaveClass(/dark/);
}

test('openui: every component is accessible in light and dark', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Scripted gallery', 'openui-gallery');

	await page.goto(`/agents/${agent.id}`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Show every component');
	await composer.press('Enter');
	await page.waitForURL(/\/threads\/[0-9a-f-]{36}$/);
	const thread = new URL(page.url()).pathname;
	const block = page.getByTestId('assistant-message').first().getByTestId('openui-block');
	await expect(block.getByRole('heading', { name: 'Component gallery' })).toBeVisible();
	await expect(block.getByTestId('openui-error-indicator')).toHaveCount(0);

	for (const theme of ['light', 'dark'] as const) {
		await setTheme(page, theme);
		await page.goto(thread);
		await expect(block.getByRole('button', { name: 'Save' })).toBeEnabled();
		// Charts draw after they load; the last one is the Vega-Lite chart.
		await expect(
			block.locator('[data-ou="VegaLite"] svg, [data-ou="VegaLite"] canvas').first()
		).toBeVisible();
		await page.waitForLoadState('networkidle');
		await expectAccessible(page, `openui gallery (${theme})`);
	}
	await setTheme(page, 'light');
});
