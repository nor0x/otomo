import type { APIRequestContext, Page } from '@playwright/test';
import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 26 HD-14: every design of the built-in pack renders on the home page without falling back, passes axe in
// light and dark where its theme allows, and leaves a screenshot for review (1600×1000, the preview size; the
// pack's previews/ are made from these, see docs/guides/home-designs.md).

const headers = { 'X-Otomo-Client': 'web' };

/** The built-in designs and the schemes their themes allow ("both": they follow the app). */
const designs: { name: string; title: string; schemes: ('light' | 'dark')[] }[] = [
	{ name: 'room', title: 'Room', schemes: ['light', 'dark'] },
	{ name: 'mission-control', title: 'Mission control', schemes: ['dark'] },
	{ name: 'kanban', title: 'Kanban', schemes: ['light', 'dark'] },
	{ name: 'terminal', title: 'Terminal', schemes: ['dark'] },
	{ name: 'synthwave', title: 'Synthwave', schemes: ['dark'] },
	{ name: 'pixel-party', title: 'Pixel party', schemes: ['dark'] },
	{ name: 'realm', title: 'Realm', schemes: ['dark'] },
	{ name: 'doodle', title: 'Doodle', schemes: ['light'] }
];

async function putPreference(
	request: APIRequestContext,
	key: string,
	change: (value: Record<string, unknown>) => Record<string, unknown>
): Promise<void> {
	const current = await request.get(`/api/preferences/${key}`, { headers });
	const { value } = (await current.json()) as { value: Record<string, unknown> };
	const saved = await request.put(`/api/preferences/${key}`, {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: change(value)
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

async function show(page: Page, design: string, scheme: 'light' | 'dark'): Promise<void> {
	await putPreference(page.request, 'appearance', (v) => ({ ...v, theme: scheme, appTheme: null }));
	await putPreference(page.request, 'home', (v) => ({
		...v,
		designId: `otomo/otomo#${design}`,
		phoneDesignId: null
	}));
	await page.goto('/');
	const surface = page.getByTestId('home-surface');
	await expect(surface).toBeVisible();
	await expect(page.getByTestId('home-fallback')).toHaveCount(0);
	// The app's mode applies to designs that follow it; a one-scheme theme sets its own on the surface.
	if (scheme === 'dark') await expect(page.locator('html')).toHaveClass(/\bdark\b/);
	else await expect(page.locator('html')).not.toHaveClass(/\bdark\b/);
	// Fonts and avatars settle before the check and the screenshot.
	await page.evaluate(() => document.fonts.ready);
	await page.waitForLoadState('networkidle');
}

test('built-in home designs: each renders, passes axe in its schemes and leaves a screenshot', async ({
	page
}, info) => {
	test.setTimeout(180_000);
	await page.setViewportSize({ width: 1600, height: 1000 });
	await signIn(page, '/');

	// A crew with something to show: one asks the user, one works, one has finished.
	// Plain names read well in the previews; the server gives repeated names their own slugs.
	const asker = await scriptedAgent(page.request, 'Nova', 'inbox');
	const worker = await scriptedAgent(page.request, 'Orbit', 'slow');
	const done = await scriptedAgent(page.request, 'Sage', 'echo');
	for (const [agent, text] of [
		[asker, 'Deploy the site'],
		[worker, 'Summarize the papers'],
		[done, 'Say hello']
	] as const) {
		const sent = await page.request.post(`/api/agents/${agent.id}/submissions`, {
			headers,
			data: { requestId: `designs-${agent.id}`, text, attachments: [] }
		});
		expect(sent.ok(), await sent.text()).toBe(true);
	}

	try {
		for (const design of designs) {
			for (const scheme of design.schemes) {
				await test.step(`${design.title} (${scheme})`, async () => {
					await show(page, design.name, scheme);
					const surface = page.getByTestId('home-surface');
					if (design.schemes.length === 1)
						await expect(surface).toHaveAttribute('data-home-scheme', scheme);
					if (design.name === 'pixel-party' || design.name === 'doodle') {
						// The theme's pack font (Otomo Pixel, Gochi Hand) is the heading's font, and it loaded.
						const family = await surface
							.locator('h1')
							.first()
							.evaluate((el) =>
								getComputedStyle(el).fontFamily.split(',')[0].replaceAll('"', '').trim()
							);
						await expect
							.poll(() =>
								page.evaluate(
									(name) =>
										[...document.fonts].some(
											(f) => f.family.replaceAll('"', '') === name && f.status === 'loaded'
										),
									family
								)
							)
							.toBe(true);
					}
					if (design.name === 'realm') {
						// The isle is a script block that becomes ready; the party lists every hero.
						await expect(
							surface.locator('[data-testid="home-script"][data-ref="otomo/otomo#realm-map"]')
						).toHaveAttribute('data-state', 'ready');
						await expect(surface.getByRole('heading', { name: 'Your party' })).toBeVisible();
						// Other tests may have made more agents: the party shows up to seven.
						await expect(surface.locator('.unit').first()).toBeVisible();
						// Let the heroes settle at their places for the screenshot.
						await page.waitForTimeout(1500);
					}
					if (design.name === 'synthwave') {
						// The horizon is a script block: a sandboxed frame that says it is ready.
						await expect(surface.locator('iframe[sandbox="allow-scripts"]')).toHaveCount(1);
					}
					if (design.name === 'kanban') {
						await expect(surface.getByRole('heading', { name: /^Needs you/ })).toBeVisible();
						await expect(surface.getByRole('heading', { name: 'Done' })).toBeVisible();
					}
					if (design.name === 'doodle') {
						// Every agent gets a desk with its avatar as the head.
						await expect(surface.locator('.unit .head').first()).toBeVisible();
					}
					if (design.name === 'terminal') {
						await expect(surface.locator('table')).toContainText(/\[(RUN|IDLE|ASK)\]/);
					}
					await expectAccessible(page, `${design.title} (${scheme})`);
					await page.screenshot({ path: info.outputPath(`${design.name}-${scheme}.png`) });
					// The surface alone: the source of the pack's preview image.
					await surface.screenshot({
						path: info.outputPath(`${design.name}-${scheme}-surface.png`)
					});
				});
			}
		}
	} finally {
		await putPreference(page.request, 'home', (v) => ({ ...v, designId: null }));
		await putPreference(page.request, 'appearance', (v) => ({ ...v, theme: 'system' }));
	}
});
