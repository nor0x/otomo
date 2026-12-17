import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn, withRunningNow } from './helpers.ts';

// Spec 19 UI-12 and spec 23 §7.2: the room shows live status from `agent.status`, "Running now" on the board
// lists active runs and can stop them. Two agents: an idle echo agent and the slow scripted agent.

test('overview: live agent status and running now', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const idle = await scriptedAgent(page.request, 'Quiet helper', 'echo');
	const busy = await scriptedAgent(page.request, 'Busy worker', 'slow');
	await withRunningNow(page.request);
	await page.reload();

	// The room (spec 23 §7.2) puts each agent in a group: idle agents are "Around", running ones "Working".
	// An agent that changes groups is in both for the moment of the move: find it by its group.
	const card = (id: string, group: string) =>
		page.locator(`[data-testid="room-agent"][data-agent="${id}"][data-group="${group}"]`);
	const running = page.getByTestId('running-now');
	await expect(card(idle.id, 'around')).toBeVisible();
	await expect(card(busy.id, 'around')).toBeVisible();
	await expect(running.locator(`a[href^="/agents/${busy.id}/"]`)).toHaveCount(0);

	// Start a run outside this page; the card and "Running now" follow the events.
	const response = await page.request.post(`/api/agents/${busy.id}/submissions`, {
		headers: { 'X-Otomo-Client': 'web' },
		data: { requestId: `overview-${Date.now()}`, text: 'Work slowly', attachments: [] }
	});
	expect(response.ok()).toBe(true);
	const { threadId } = (await response.json()) as { threadId: string };

	await expect(card(busy.id, 'working').getByTestId('room-bubble')).toBeVisible();
	await expect(card(busy.id, 'working').getByTestId('room-elapsed')).toHaveText(/^\d+:\d\d$/);
	await expect(card(idle.id, 'around')).toBeVisible();
	const row = running.getByTestId('running-run').filter({ hasText: 'Busy worker' });
	await expect(row).toHaveCount(1);
	await expect(row.getByRole('link', { name: 'Busy worker' })).toHaveAttribute(
		'href',
		`/agents/${busy.id}/threads/${threadId}`
	);
	await page.screenshot({ path: info.outputPath('overview.png') });

	// Stop it from the overview.
	await row.getByRole('button', { name: "Stop Busy worker's run" }).click();
	await expect(row).toHaveCount(0);
	await expect(card(busy.id, 'around')).toBeVisible();
	await expect(card(busy.id, 'working')).toHaveCount(0);

	// The avatar opens the agent's latest thread.
	await card(busy.id, 'around').getByRole('link').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${busy.id}/threads/${threadId}$`));

	// Mobile: one column.
	await page.goto('/');
	await page.setViewportSize({ width: 390, height: 800 });
	await expect(card(busy.id, 'around')).toBeVisible();
	await page.screenshot({ path: info.outputPath('overview-mobile.png'), fullPage: true });
});
