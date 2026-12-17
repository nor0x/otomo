import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 23 AF-08: the agent space. One header (face, name, @slug, status, Stop) and the tabs Chat, Computer (only with
// a sandbox), Activity (runs, logs, usage filtered to the agent) and Settings; the old runs and logs routes redirect.

const headers = { 'X-Otomo-Client': 'web' };

test('agent space: header, every tab, Activity and the redirects', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const stamp = Date.now();
	const plain = await scriptedAgent(page.request, `Space plain ${stamp}`, 'echo');
	const boxed = await scriptedAgent(page.request, `Space boxed ${stamp}`, 'echo', {
		sandbox: true
	});
	const sent = await page.request.post(`/api/agents/${plain.id}/submissions`, {
		headers,
		data: { requestId: `space-${stamp}`, text: 'Hello there', attachments: [] }
	});
	expect(sent.ok()).toBe(true);

	await page.goto(`/agents/${plain.id}`);
	const header = page.getByTestId('agent-space-header');
	await expect(header.getByRole('heading', { level: 1 })).toHaveText(`Space plain ${stamp}`);
	await expect(header).toContainText(`@${plain.slug}`);
	const tabs = header.getByRole('navigation').getByRole('link');
	// No sandbox: no Computer tab.
	await expect(tabs).toHaveText(['Chat', 'Profile', 'Activity', 'Settings']);
	await expect(header.locator('[data-tab="chat"]')).toHaveAttribute('aria-current', 'page');
	await expect(page.getByText('Echo: Hello there')).toBeVisible();

	// Activity: runs, logs, usage.
	await header.locator('[data-tab="activity"]').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${plain.id}/activity$`));
	const run = page.getByTestId('agent-run');
	await expect(run).toHaveCount(1);
	await expect(run).toHaveAttribute('data-status', 'Completed');
	await page.screenshot({ path: info.outputPath('agent-space-runs.png') });
	await expectAccessible(page, 'agent space activity');
	await page.locator('[data-activity-tab="logs"]').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${plain.id}/activity/logs$`));
	await page.locator('[data-activity-tab="usage"]').click();
	// The chat and its title: at least one model call.
	await expect(page.getByTestId('agent-usage-total')).toContainText(/[1-9]\d* calls/);
	await expect(page.getByTestId('agent-usage-models')).toBeVisible();

	// The other tabs.
	await header.locator('[data-tab="settings"]').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${plain.id}/settings$`));
	await expect(header.locator('[data-tab="settings"]')).toHaveAttribute('aria-current', 'page');
	await header.locator('[data-tab="chat"]').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${plain.id}/threads/`));

	// The old routes redirect.
	await page.goto(`/agents/${plain.id}/runs`);
	await expect(page).toHaveURL(new RegExp(`/agents/${plain.id}/activity/runs$`));
	await page.goto(`/agents/${plain.id}/logs`);
	await expect(page).toHaveURL(new RegExp(`/agents/${plain.id}/activity/logs$`));

	// With a sandbox the Computer tab shows.
	await page.goto(`/agents/${boxed.id}/settings`);
	const boxedTabs = page
		.getByTestId('agent-space-header')
		.getByRole('navigation')
		.getByRole('link');
	await expect(boxedTabs).toHaveText(['Chat', 'Profile', 'Computer', 'Activity', 'Settings']);
	await page.locator('[data-tab="computer"]').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${boxed.id}/computer$`));
});

test('agent space: usage of one agent only', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const agent = await scriptedAgent(page.request, `Space usage ${Date.now()}`, 'echo');
	const from = new Date(Date.now() - 24 * 3600_000).toISOString();
	const all = (await (
		await page.request.get(`/api/usage?groupBy=agent&from=${encodeURIComponent(from)}`, { headers })
	).json()) as { rows: { key: string }[] };
	const mine = (await (
		await page.request.get(
			`/api/usage?groupBy=agent&agentId=${agent.id}&from=${encodeURIComponent(from)}`,
			{ headers }
		)
	).json()) as { rows: { key: string }[]; agentId: string };
	expect(mine.agentId).toBe(agent.id);
	expect(mine.rows.every((row) => row.key === agent.id)).toBe(true);
	expect(all.rows.length).toBeGreaterThanOrEqual(mine.rows.length);
});
