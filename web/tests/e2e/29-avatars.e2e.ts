import { readFile } from 'node:fs/promises';
import { extname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { expectAccessible } from './axe.ts';
import { expect, test, type APIRequestContext, type Locator } from './fixtures.ts';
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
	const inRail = page.locator(`[data-testid="rail-agent"][data-agent="${agent.id}"] [data-seed]`);
	await expect(inRail).toHaveAttribute('data-seed', before!);

	await page.getByLabel('Name').fill('Face keeper renamed');
	await page.getByLabel('Slug').fill('face-keeper-renamed');
	await page.getByTestId('save-bar').getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();

	await page.reload();
	await expect(page.getByLabel('Name', { exact: true })).toHaveValue('Face keeper renamed');
	expect(await face(page.getByTestId('agent-look'))).toBe(before);
	await expect(inRail).toHaveAttribute('data-seed', before!);

	await page.goto('/agents');
	await expect(
		page.locator(`[data-avatar][data-seed="${before}"]`).first(),
		'the agents list draws the same face'
	).toBeVisible();
});

/** The helper of the moods script; a rerun of this file reuses it, so its slug stays `moods-helper`. */
async function moodsHelper(request: APIRequestContext): Promise<{ id: string; slug: string }> {
	const page = (await (
		await request.get('/api/agents?limit=200', { headers: { 'X-Otomo-Client': 'web' } })
	).json()) as { items: { id: string; slug: string }[] };
	return (
		page.items.find((a) => a.slug === 'moods-helper') ??
		(await scriptedAgent(request, 'Moods helper', 'moods-helper'))
	);
}

test('avatars: the mood follows a run through thinking, a tool, waiting and done', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const helper = await moodsHelper(page.request);
	expect(helper.slug).toBe('moods-helper');
	const lead = await scriptedAgent(page.request, 'Moods lead', 'moods-lead', { delegation: true });

	await page.goto(`/agents/${lead.id}/threads/new`);
	const face = page.getByTestId('chat-header').locator('[data-avatar]');
	await expect(face).toHaveAttribute('data-mood', 'neutral');
	// Every mood the face shows, in order: "thinking" may last only a moment on a fast machine.
	await page.evaluate(() => {
		const mood = () =>
			document
				.querySelector('[data-testid="chat-header"] [data-avatar]')
				?.getAttribute('data-mood') ?? '';
		const seen: string[] = [mood()];
		(window as unknown as { moods: string[] }).moods = seen;
		// Sending opens the new thread, which replaces the header: watch the whole document.
		new MutationObserver(() => {
			const now = mood();
			if (now && seen[seen.length - 1] !== now) seen.push(now);
		}).observe(document.body, { attributes: true, childList: true, subtree: true });
	});
	const moods = () => page.evaluate(() => (window as unknown as { moods: string[] }).moods);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Go.');
	await composer.press('Enter');

	// The model works (no text streams yet): thinking. The wait-mode delegation runs: focused. A question: alert.
	await expect(face).toHaveAttribute('data-mood', 'focused', { timeout: 10_000 });
	const order = await moods();
	expect(order).toContain('thinking');
	expect(order.indexOf('thinking')).toBeLessThan(order.indexOf('focused'));
	await expect(face).toHaveAttribute('data-mood', 'alert', { timeout: 15_000 });
	await page
		.locator('[data-testid="input-card"][data-status="pending"]')
		.getByTestId('option-yes')
		.click();
	// Done: back to neutral, and the answer is there.
	await expect(page.getByTestId('assistant-message').last()).toContainText('All wrapped up.');
	await expect(face).toHaveAttribute('data-mood', 'neutral');
});

test('avatars: the motion preference turns living avatars static and back', async ({ page }) => {
	await signIn(page, '/settings/appearance');
	const preview = page.getByTestId('avatar-motion-preview').locator('[data-avatar]');
	await expect(preview).toBeVisible();
	// Before any change: a saved change shows a toast that fades in.
	await expectAccessible(page, 'appearance settings with avatar motion');
	await page.getByTestId('avatar-motion-still').click();
	await expect(preview).toHaveAttribute('data-avatar', 'static');
	await expect(page.getByTestId('avatar-motion-still')).toHaveAttribute('aria-pressed', 'true');
	// A calm avatar waiting for an answer looks at the viewer instead of following the cursor; it is living again.
	await page.getByTestId('avatar-motion-calm').click();
	await expect(preview).toHaveAttribute('data-avatar', 'live');
	await expect(preview).toHaveAttribute('data-mood', 'alert');
	await page.getByTestId('avatar-motion-auto').click();
	await expect(page.getByTestId('avatar-motion-auto')).toHaveAttribute('aria-pressed', 'true');
});

/** A skill to equip; a rerun of this file reuses it. */
async function toneSkill(request: APIRequestContext): Promise<{ id: string; name: string }> {
	const headers = { 'X-Otomo-Client': 'web' };
	const skills = (await (await request.get('/api/skills', { headers })).json()) as {
		id: string;
		name: string;
	}[];
	const existing = skills.find((s) => s.name === 'tone-guide');
	if (existing) return existing;
	const response = await request.post('/api/skills', {
		headers,
		data: {
			name: 'tone-guide',
			description: 'Keeps a friendly, plain tone.',
			body: 'Write plainly.'
		}
	});
	expect(response.status()).toBe(201);
	return (await response.json()) as { id: string; name: string };
}

test('avatars: create an agent from a template with a picked face and a skill; it greets and keeps its face', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents/new');
	const skill = await toneSkill(page.request);
	await page.reload();

	// 1. What should it do? The writer template.
	await page.getByTestId('template-writer').click();
	// 2. Meet your agent: name and description prefilled, the template's face in the middle of the picker.
	const meet = page.getByTestId('new-agent-meet');
	await expect(meet.getByLabel('Name')).toHaveValue('Writer');
	const name = `Picked face ${Date.now() % 100_000}`;
	await meet.getByLabel('Name').fill(name);
	const options = meet.getByTestId('avatar-option');
	await expect(options).toHaveCount(9);
	await expect(options.nth(4)).toHaveAttribute('data-seed', 'writer.2');
	await expect(options.nth(4)).toHaveAttribute('aria-checked', 'true');
	const before = await options.nth(0).getAttribute('data-seed');
	await meet.getByTestId('avatar-shuffle').click();
	await expect(options.nth(0)).not.toHaveAttribute('data-seed', before ?? '');
	await expect(options.nth(4)).toHaveAttribute('data-seed', 'writer.2');
	const picked = (await options.nth(2).getAttribute('data-seed')) ?? '';
	await options.nth(2).click();
	await expect(options.nth(2)).toHaveAttribute('aria-checked', 'true');
	await expect(meet.getByTestId('avatar-moods').locator('[data-seed]')).toHaveCount(5);
	await expect(meet.getByTestId('avatar-moods').locator(`[data-seed="${picked}"]`)).toHaveCount(5);
	// 3. Equip it: the skill.
	await page
		.getByTestId('equip-skills')
		.getByLabel(/tone-guide/)
		.check();
	await page.getByTestId('create-agent').click();

	// The new agent's empty chat: its living avatar greets with its name and description.
	await expect(page).toHaveURL(/\/agents\/[0-9a-f-]+\/threads\/new$/);
	const id = /\/agents\/([0-9a-f-]+)\//.exec(page.url())![1];
	const greeting = page.getByTestId('agent-greeting');
	await expect(greeting.getByTestId('agent-greeting-bubble')).toContainText(`Hi, I'm ${name}.`);
	await expect(greeting.locator('[data-avatar="live"]')).toHaveAttribute('data-seed', picked);
	await expectAccessible(page, 'new agent greeting');

	// The face and the skill persist.
	const agent = (await (
		await page.request.get(`/api/agents/${id}`, { headers: { 'X-Otomo-Client': 'web' } })
	).json()) as {
		appearance: { avatarSeed: string; color: string };
		currentVersion: { config: { skillIds: string[] }; changeNote: string | null };
	};
	expect(agent.appearance.avatarSeed).toBe(picked);
	expect(agent.appearance.color).toMatch(/^#[0-9a-f]{6}$/);
	expect(agent.currentVersion.config.skillIds).toContain(skill.id);
	await page.reload();
	await expect(page.getByTestId('chat-header').locator('[data-avatar]')).toHaveAttribute(
		'data-seed',
		picked
	);

	// Agent editor, General: "Change look" picks another face, saved with the editor.
	await page.goto(`/agents/${id}/settings`);
	await page.getByTestId('change-look').click();
	const dialog = page.getByRole('dialog');
	await expect(dialog.getByTestId('avatar-option').nth(4)).toHaveAttribute('data-seed', picked);
	const other = (await dialog.getByTestId('avatar-option').nth(0).getAttribute('data-seed')) ?? '';
	await dialog.getByTestId('avatar-option').nth(0).click();
	await dialog.getByTestId('avatar-save').click();
	await expect(page.getByTestId('agent-look').locator('[data-avatar]')).toHaveAttribute(
		'data-seed',
		other
	);
	await page.getByTestId('save-bar').getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();
	await page.reload();
	await expect(page.getByTestId('agent-look').locator('[data-avatar]')).toHaveAttribute(
		'data-seed',
		other
	);
});

test('new agent: a skill that runs scripts turns the sandbox on, so a blank agent with it can be created', async ({
	page
}) => {
	await signIn(page, '/agents/new');
	await page.getByTestId('blank-agent').click();
	await page
		.getByTestId('new-agent-meet')
		.getByLabel('Name')
		.fill(`Docs ${Date.now() % 100_000}`);

	// A blank agent starts without a sandbox; the user may tick it.
	const sandbox = page.getByTestId('new-agent-sandbox');
	await expect(sandbox).not.toBeChecked();
	await expect(sandbox).toBeEnabled();

	// docx ships scripts: the sandbox ticks itself, locks and says why; unticking docx unlocks it again.
	const docx = page.getByTestId('equip-skills').getByRole('checkbox', { name: /^docx / });
	await docx.check();
	await expect(sandbox).toBeChecked();
	await expect(sandbox).toBeDisabled();
	await expect(page.getByTestId('equip-sandbox')).toContainText(
		'These skills run scripts in it: docx.'
	);
	await docx.uncheck();
	await expect(sandbox).not.toBeChecked();
	await expect(sandbox).toBeEnabled();
	await docx.check();
	await expectAccessible(page, 'new agent with a sandbox');

	await page.getByTestId('create-agent').click();
	await expect(page).toHaveURL(/\/agents\/[0-9a-f-]+\/threads\/new$/);
	const id = /\/agents\/([0-9a-f-]+)\//.exec(page.url())![1];
	const agent = (await (
		await page.request.get(`/api/agents/${id}`, { headers: { 'X-Otomo-Client': 'web' } })
	).json()) as {
		currentVersion: { config: { skillIds: string[]; sandbox: { enabled: boolean } } };
	};
	expect(agent.currentVersion.config.sandbox.enabled).toBe(true);
	expect(agent.currentVersion.config.skillIds).toHaveLength(1);
});
