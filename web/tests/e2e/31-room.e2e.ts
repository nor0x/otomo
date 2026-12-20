import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { resetLayout, scriptedAgent, signIn } from './helpers.ts';

// Spec 23 AF-07: the room. Three agents (one waiting for approval, one running, one idle) stand in their groups and
// move when their status changes; a single approval is answered in place; the crew composer starts a thread.

const headers = { 'X-Otomo-Client': 'web' };

test('room: groups follow the status, inline approval, stop, crew composer', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 1000 });
	await signIn(page, '/');
	await resetLayout(page.request);
	const stamp = Date.now();
	const approver = await scriptedAgent(page.request, `Room approver ${stamp}`, 'approvals', {
		approvals: true,
		sandbox: true,
		builtins: ['ask_user', 'shell']
	});
	const runner = await scriptedAgent(page.request, `Room runner ${stamp}`, 'slow');
	const idler = await scriptedAgent(page.request, `Room idler ${stamp}`, 'echo');
	// Two agents may share a name: the composer's menu lists both.
	for (let i = 0; i < 2; i++) await scriptedAgent(page.request, `Room twin ${stamp}`, 'echo');
	await page.reload();

	// An agent that changes groups is in both for the moment of the move: find it by its group.
	const card = (id: string, group: string) =>
		page.locator(`[data-testid="room-agent"][data-agent="${id}"][data-group="${group}"]`);
	await expect(card(approver.id, 'around')).toBeVisible();
	await expect(card(runner.id, 'around')).toBeVisible();
	await expect(card(idler.id, 'around')).toBeVisible();

	for (const [agent, text] of [
		[approver, 'Run the tests and deploy.'],
		[runner, 'Work slowly']
	] as const) {
		const response = await page.request.post(`/api/agents/${agent.id}/submissions`, {
			headers,
			data: { requestId: `room-${agent.id}`, text, attachments: [] }
		});
		expect(response.ok()).toBe(true);
	}

	// They move: the approver needs the user, the runner works, the idler stays around.
	await expect(card(approver.id, 'needs')).toBeVisible();
	await expect(card(approver.id, 'needs').getByTestId('room-need')).toContainText('shell');
	await expect(card(runner.id, 'working').getByTestId('room-bubble')).toBeVisible();
	await expect(card(idler.id, 'around')).toBeVisible();
	await page.screenshot({ path: info.outputPath('room.png'), fullPage: true });
	await expectAccessible(page, 'room');

	// Approve in place: the shell runs, then the agent asks a question and needs the user again.
	await card(approver.id, 'needs').getByTestId('room-approve').click();
	await expect(card(approver.id, 'needs').getByTestId('room-need')).toContainText('Which regions', {
		timeout: 15_000
	});
	await expect(card(approver.id, 'needs').getByTestId('room-approve')).toHaveCount(0);
	const approvals = (await (
		await page.request.get(`/api/input-requests?agentId=${approver.id}&status=Answered`, {
			headers
		})
	).json()) as { items: { kind: string }[] };
	expect(approvals.items.map((r) => r.kind)).toContain('Approval');

	// Stop the runner from the room: it is around again.
	await card(runner.id, 'working').hover();
	await card(runner.id, 'working').getByTestId('room-stop').click();
	await expect(card(runner.id, 'around')).toBeVisible();
	await expect(card(runner.id, 'working')).toHaveCount(0);

	// The crew composer: to the idler, and the new thread opens.
	await page.getByTestId('crew-to').click();
	await expect(page.getByRole('menuitem', { name: `Room twin ${stamp}` })).toHaveCount(2);
	await page.getByRole('menuitem', { name: `Room idler ${stamp}` }).click();
	await expect(page.getByTestId('crew-to')).toHaveAttribute('data-agent', idler.id);
	await page.getByTestId('crew-text').fill('Hello from the room');
	await page.getByTestId('crew-send').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${idler.id}/threads/[0-9a-f-]{36}$`));
	await expect(page.getByText('Echo: Hello from the room')).toBeVisible();

	// Back in the room the composer remembers the idler.
	await page.goto('/');
	await expect(page.getByTestId('crew-to')).toHaveAttribute('data-agent', idler.id);
});

test('room: resting agents, room options and the board', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 1000 });
	await signIn(page, '/');
	await resetLayout(page.request);
	const sleeper = await scriptedAgent(page.request, `Room sleeper ${Date.now()}`, 'echo');
	const disabled = await page.request.put(`/api/agents/${sleeper.id}/enabled`, {
		headers,
		data: { enabled: false }
	});
	expect(disabled.ok(), await disabled.text()).toBe(true);
	await page.reload();

	const resting = page.getByTestId('room-resting');
	await expect(resting).toBeVisible();
	await expect(resting).not.toHaveAttribute('open');
	await expect(
		resting.locator(`[data-agent="${sleeper.id}"][data-group="resting"]`)
	).toBeAttached();

	// "Arrange" opens the room options and the board's edit mode.
	await page.getByTestId('room-arrange').click();
	await expect(page.getByTestId('dashboard')).toHaveAttribute('data-editing', 'true');
	const options = page.getByTestId('room-options');
	await options.getByLabel('Show resting (disabled) agents in the room').check();
	await expect(resting).toHaveAttribute('open');
	await options.getByLabel('Show the board below the room').uncheck();
	await expect(page.getByTestId('dashboard')).toHaveCount(0);

	await resetLayout(page.request);
});
