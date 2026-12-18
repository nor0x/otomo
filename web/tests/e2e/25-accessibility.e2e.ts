import { expectAccessible } from './axe.ts';
import { expect, test, type Page } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 19 UI-14: no serious or critical axe violations on the main pages (D55), in the light and the dark theme,
// with the command palette, a dialog and a menu open, and the shell at 390 px. `/setup` is checked in 01-shell,
// the only time a server shows it. The main pages are the app's top-level pages, every Settings section, and one
// of each kind of agent page (chat with an answer, tool cards and an approval card; editor; computer; run trace).

test.describe.configure({ mode: 'serial' });

const headers = { 'X-Otomo-Client': 'web' };

async function setTheme(page: Page, theme: 'light' | 'dark') {
	await page.goto('/settings/appearance');
	await page.getByTestId(`theme-${theme}`).click();
	if (theme === 'dark') await expect(page.locator('html')).toHaveClass(/dark/);
	else await expect(page.locator('html')).not.toHaveClass(/dark/);
}

/** Opens a page and waits until it has loaded its data (no request for 500 ms) and shown what `ready` waits for. */
async function open(page: Page, path: string, ready?: (page: Page) => Promise<void>) {
	await page.goto(path);
	await expect(page.locator('main')).toBeVisible();
	await page.waitForLoadState('networkidle');
	if (ready) await ready(page);
}

let pages: { name: string; path: string; ready?: (page: Page) => Promise<void> }[] = [];

test('main pages: light and dark theme', async ({ page }) => {
	test.setTimeout(300_000);
	await page.setViewportSize({ width: 1280, height: 900 });

	await page.goto('/connect');
	await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
	await expectAccessible(page, '/connect');
	await page.goto('/login');
	await expect(page.getByLabel('Email')).toBeVisible();
	await expectAccessible(page, '/login');

	await signIn(page, '/');

	// A chat with a finished answer and tool cards, and one waiting for an approval (fake provider scripts).
	const writer = await scriptedAgent(page.request, 'Accessible writer', 'chat-tools');
	await page.goto(`/agents/${writer.id}/threads/new`);
	await page.getByLabel('Message', { exact: true }).fill('Summarize http://127.0.0.1:9/status');
	await page.getByLabel('Message', { exact: true }).press('Enter');
	await expect(page.getByTestId('assistant-message').last()).toHaveAttribute(
		'data-state',
		'Sealed'
	);
	const chat = page.url().replace(/^https?:\/\/[^/]+/, '');

	const asker = await scriptedAgent(page.request, 'Accessible asker', 'approvals', {
		approvals: true,
		sandbox: true,
		builtins: ['ask_user', 'shell']
	});
	await page.goto(`/agents/${asker.id}/threads/new`);
	await page.getByLabel('Message', { exact: true }).fill('Run the tests and deploy.');
	await page.getByLabel('Message', { exact: true }).press('Enter');
	const approval = page.locator('[data-testid="input-card"][data-kind="Approval"]');
	await expect(approval).toHaveAttribute('data-status', 'pending');
	const approvalChat = page.url().replace(/^https?:\/\/[^/]+/, '');

	// Spec 23 AF-16: a chat with guests, one that answered and one waiting for an approval in the host thread.
	const host = await scriptedAgent(page.request, 'Accessible host', 'echo');
	const helper = await scriptedAgent(page.request, 'Accessible helper', 'echo');
	const checker = await scriptedAgent(page.request, 'Accessible checker', 'mention-guest', {
		approvals: true,
		sandbox: true,
		builtins: ['shell']
	});
	await page.goto(`/agents/${host.id}/threads/new`);
	await page
		.getByLabel('Message', { exact: true })
		.fill(`@${helper.slug} and @${checker.slug} look, then @${host.slug} sum up`);
	await page.getByLabel('Message', { exact: true }).press('Enter');
	await expect(page.getByTestId('guest-message')).toHaveAttribute('data-status', 'Completed');
	await expect(
		page.getByTestId('guest-turn').locator('[data-testid="input-card"][data-kind="Approval"]')
	).toHaveAttribute('data-status', 'pending');
	const guestChat = page.url().replace(/^https?:\/\/[^/]+/, '');

	const runs = (await (
		await page.request.get(`/api/agents/${writer.id}/runs`, { headers })
	).json()) as { items: { id: string }[] };
	expect(runs.items.length).toBeGreaterThan(0);

	await page.goto('/settings');
	const settingsNav = page.getByRole('navigation', { name: 'Settings sections' });
	await expect(settingsNav.getByRole('link', { name: 'About' })).toBeVisible();
	const sections = await settingsNav
		.getByRole('link')
		.evaluateAll((links) => links.map((l) => new URL((l as HTMLAnchorElement).href).pathname));
	expect(sections.length).toBeGreaterThan(10);

	const chatReady = async (p: Page) => {
		await expect(p.getByTestId('assistant-message').first()).toBeVisible();
	};
	pages = [
		{ name: 'room', path: '/' },
		{ name: 'onboarding', path: '/onboarding' },
		{ name: 'inbox', path: '/inbox' },
		{ name: 'agents', path: '/agents' },
		{ name: 'new agent', path: '/agents/new' },
		{ name: 'chat', path: chat, ready: chatReady },
		{
			name: 'chat with an approval',
			path: approvalChat,
			ready: async (p) => {
				await expect(p.locator('[data-testid="input-card"][data-kind="Approval"]')).toHaveAttribute(
					'data-status',
					'pending'
				);
			}
		},
		{
			name: 'chat with guests',
			path: guestChat,
			ready: async (p) => {
				await expect(p.getByTestId('guest-message')).toBeVisible();
				await expect(p.getByTestId('guest-turn')).toBeVisible();
				await expect(p.getByTestId('chat-guests')).toBeVisible();
			}
		},
		{
			name: 'profile',
			path: `/agents/${writer.id}/profile`,
			ready: async (p) => {
				await expect(p.getByTestId('agent-profile')).toBeVisible();
			}
		},
		{ name: 'library', path: '/library' },
		{ name: 'agent editor', path: `/agents/${writer.id}/settings` },
		{ name: 'computer', path: `/agents/${asker.id}/computer` },
		{ name: 'run trace', path: `/runs/${runs.items[0].id}` },
		{ name: 'artifacts', path: '/artifacts' },
		{ name: 'jobs', path: '/jobs' },
		{ name: 'knowledge', path: '/knowledge' },
		{ name: 'skills', path: '/skills' },
		{ name: 'usage', path: '/usage' },
		{ name: 'logs', path: '/logs' },
		...sections.map((path) => ({ name: `settings ${path}`, path }))
	];

	try {
		for (const theme of ['light', 'dark'] as const) {
			await setTheme(page, theme);
			for (const { name, path, ready } of pages) {
				await open(page, path, ready);
				await expectAccessible(page, `${name} (${theme})`);
			}

			// Open layers: the command palette, a dialog (keyboard shortcuts) and a menu (chat actions).
			await open(page, chat, chatReady);
			await page.keyboard.press('Control+k');
			await expect(page.getByTestId('palette-input')).toBeVisible();
			await expectAccessible(page, `command palette (${theme})`);
			await page.keyboard.press('Escape');
			await expect(page.getByRole('dialog', { name: 'Command palette' })).toBeHidden();
			await page.keyboard.press('Control+/');
			await expect(page.getByRole('dialog')).toBeVisible();
			await expectAccessible(page, `shortcuts dialog (${theme})`);
			await page.keyboard.press('Escape');
			await expect(page.getByRole('dialog')).toBeHidden();
			await page.getByRole('button', { name: 'Chat actions' }).click();
			await expect(page.getByRole('menu')).toBeVisible();
			await expectAccessible(page, `chat actions menu (${theme})`);
			await page.keyboard.press('Escape');
		}
	} finally {
		await setTheme(page, 'light');
	}
});

test('the shell at 390 px: bottom tabs and the Library', async ({ page }) => {
	await page.setViewportSize({ width: 390, height: 800 });
	await signIn(page, '/');
	await expect(page.getByTestId('bottom-tabs')).toBeVisible();
	await expectAccessible(page, 'overview at 390 px');
	await page.getByTestId('bottom-tabs').getByRole('link', { name: 'Library' }).click();
	await expect(page.getByTestId('library')).toBeVisible();
	await expectAccessible(page, 'Library at 390 px');
});

test('keyboard: skip to content, then the navigation', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 800 });
	await signIn(page, '/agents');

	// A fresh load starts the Tab order at the top of the document: the skip link comes first.
	await page.reload();
	await expect(page.locator('main#main')).toBeVisible();
	await page.keyboard.press('Tab');
	const skip = page.getByTestId('skip-to-content');
	await expect(skip).toBeFocused();
	await expect(skip).toBeVisible();
	await page.keyboard.press('Enter');
	await expect(page.locator('main#main')).toBeFocused();

	// Without skipping, the next stop is the rail's first link, with a visible focus ring.
	await page.reload();
	await expect(page.locator('main#main')).toBeVisible();
	await page.keyboard.press('Tab');
	await page.keyboard.press('Tab');
	const focused = page.locator(':focus');
	await expect(focused).toBeVisible();
	expect(await focused.evaluate((el) => el.closest('aside') !== null)).toBe(true);
	await expect(focused).not.toHaveCSS('outline-style', 'none');
});
