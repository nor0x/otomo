import { expectAccessible } from './axe.ts';
import { expect, test, type Page } from './fixtures.ts';
import { changeLayout, resetLayout, scriptedAgent, signIn } from './helpers.ts';

// Spec 23 AF-06: the rail. Every agent is in it in the user's order (dragging or Alt+↑/↓, saved to
// `layout.rail.agentIds`); hover or keyboard focus shows a card; tablets overlay the expanded rail; phones have the
// bottom tabs and an agent switcher; the command palette lists agents first.

const stamp = Date.now();

/** Three agents of this file, made by the first test that needs them. */
async function threeAgents(page: Page) {
	const listed = (await (
		await page.request.get('/api/agents?limit=200', { headers: { 'X-Otomo-Client': 'web' } })
	).json()) as { items: { id: string; slug: string; name: string }[] };
	const get = async (name: string) =>
		listed.items.find((agent) => agent.name === name) ??
		(await scriptedAgent(page.request, name, 'echo'));
	return {
		a: await get(`Rail Ada ${stamp}`),
		b: await get(`Rail Bo ${stamp}`),
		c: await get(`Rail Cy ${stamp}`)
	};
}

/** The rail's order of the given agents (the other agents of the workspace are left out). */
function railOrderOf(page: Page, ids: string[]) {
	return page
		.getByTestId('rail-agent')
		.evaluateAll((nodes) => nodes.map((n) => n.getAttribute('data-agent') ?? ''))
		.then((all) => all.filter((id) => ids.includes(id)));
}

test('rail at 1280 px: navigate, hover card, reorder by keyboard and by dragging', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	await resetLayout(page.request);
	const { a, b, c } = await threeAgents(page);
	const ids = [a.id, b.id, c.id];
	await page.reload();

	const rail = page.getByTestId('rail');
	await expect(rail).toHaveAttribute('data-expanded', 'false');
	// New agents come last, in the order they were made.
	await expect.poll(() => railOrderOf(page, ids)).toEqual([a.id, b.id, c.id]);
	const item = (id: string) => rail.locator(`[data-testid="rail-agent"][data-agent="${id}"]`);

	// Navigate by the rail: the open agent is marked.
	await item(b.id).getByTestId('rail-agent-link').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${b.id}/threads/`));
	await expect(item(b.id).getByTestId('rail-agent-link')).toHaveAttribute('aria-current', 'page');

	// Hovering shows the card; its links work.
	await page.mouse.move(600, 400);
	await item(c.id).hover();
	const card = item(c.id).getByTestId('rail-card');
	await expect(card).toBeVisible();
	await expect(card).toContainText(`Rail Cy ${stamp}`);
	await page.screenshot({ path: info.outputPath('rail-card.png') });
	await expectAccessible(page, 'rail with a hover card');
	await card.getByRole('link', { name: 'New thread' }).click();
	await expect(page).toHaveURL(new RegExp(`/agents/${c.id}/threads/new$`));

	// Alt+↑ on the focused avatar moves the agent up; the focus stays on it.
	await item(c.id).getByTestId('rail-agent-link').focus();
	await page.keyboard.press('Alt+ArrowUp');
	await expect.poll(() => railOrderOf(page, ids)).toEqual([a.id, c.id, b.id]);
	await expect(item(c.id).getByTestId('rail-agent-link')).toBeFocused();
	await expect(rail.getByText(new RegExp(`Rail Cy ${stamp} moved to place`))).toBeAttached();

	// Dragging Ada onto Bo puts her after Bo.
	await item(a.id).dragTo(item(b.id));
	await expect.poll(() => railOrderOf(page, ids)).toEqual([c.id, b.id, a.id]);

	await page.reload();
	await expect.poll(() => railOrderOf(page, ids)).toEqual([c.id, b.id, a.id]);

	// Expanded: names and one line of activity.
	await rail.getByTestId('rail-toggle').click();
	await expect(rail).toHaveAttribute('data-expanded', 'true');
	await expect(item(a.id)).toContainText(`Rail Ada ${stamp}`);
	await expect(item(a.id).getByTestId('rail-agent-activity')).toBeVisible();
	await page.screenshot({ path: info.outputPath('rail-expanded.png') });
	await expectAccessible(page, 'expanded rail');
	await rail.getByTestId('rail-new-agent').click();
	await expect(page).toHaveURL(/\/agents\/new$/);

	await changeLayout(page.request, (layout) => ({
		...layout,
		rail: { ...layout.rail, expanded: false }
	}));
});

test('rail at 800 px: collapsed, expanding overlays the content', async ({ page }, info) => {
	await page.setViewportSize({ width: 800, height: 900 });
	await signIn(page, '/');
	const { a } = await threeAgents(page);
	const rail = page.getByTestId('rail');
	await expect(rail).toBeVisible();
	await expect(rail).toHaveAttribute('data-expanded', 'false');
	await rail.getByTestId('rail-toggle').click();
	const overlay = page.getByRole('dialog');
	await expect(overlay).toBeVisible();
	await expect(overlay.locator(`[data-agent="${a.id}"]`)).toContainText(`Rail Ada ${stamp}`);
	await page.screenshot({ path: info.outputPath('rail-800-overlay.png') });
	await overlay.locator(`[data-agent="${a.id}"]`).getByTestId('rail-agent-link').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${a.id}/threads/`));
	await expect(overlay).toBeHidden();
	// The preference did not change: the overlay is the tablet's way to expand.
	await expect(rail).toHaveAttribute('data-expanded', 'false');
});

test('rail at 390 px: bottom tabs and the agent switcher', async ({ page }, info) => {
	await page.setViewportSize({ width: 390, height: 844 });
	await signIn(page, '/');
	const { a, b } = await threeAgents(page);
	await expect(page.getByTestId('rail')).toBeHidden();
	// Inbox may carry a count.
	await expect(page.getByTestId('bottom-tabs').locator('a, button')).toHaveText([
		/Room/,
		/Inbox/,
		/Library/,
		/Settings/
	]);

	await page.goto(`/agents/${a.id}/threads/new`);
	await page.getByTestId('open-agent-switcher').click();
	const switcher = page.getByTestId('agent-switcher');
	await expect(switcher).toBeVisible();
	await expect(switcher.locator(`[data-agent="${a.id}"]`)).toHaveAttribute('aria-current', 'page');
	await page.screenshot({ path: info.outputPath('switcher-390.png') });
	await expectAccessible(page, 'agent switcher at 390 px');
	await switcher.locator(`[data-agent="${b.id}"]`).click();
	await expect(page).toHaveURL(new RegExp(`/agents/${b.id}/threads/`));
	await expect(switcher).toBeHidden();
});

test('command palette: agents first, @ filters to agents, Message @x', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const { b } = await threeAgents(page);
	await page.keyboard.press('Control+k');
	const input = page.getByTestId('palette-input');
	await input.fill(`@rail bo ${stamp}`);
	const options = page.getByRole('option');
	await expect(options.first()).toContainText(`Rail Bo ${stamp}`);
	// Only agents (and their actions) with `@`.
	await expect(page.getByRole('option', { name: 'Toggle light/dark theme' })).toHaveCount(0);
	await input.fill(`message @${b.slug}`);
	await page.getByRole('option', { name: `Message @${b.slug}` }).click();
	await expect(page).toHaveURL(new RegExp(`/agents/${b.id}/threads/new$`));
});
