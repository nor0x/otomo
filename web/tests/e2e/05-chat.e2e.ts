import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 19 UI-09: a streamed answer and two tool calls render correctly, against the Fake provider
// (script tests/e2e/scripts/chat-tools.json).

test('chat: streamed answer, reasoning, plan and two tool calls', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Scripted chat', 'chat-tools');

	// An agent without threads opens an empty new chat.
	await page.goto(`/agents/${agent.id}`);
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/new$`));
	await expect(page.getByTestId('agent-greeting-bubble')).toContainText("Hi, I'm Scripted chat.");

	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Summarize http://127.0.0.1:9/status');
	await composer.press('Enter');

	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/[0-9a-f-]+$`));
	await expect(page.getByTestId('user-message')).toHaveText('Summarize http://127.0.0.1:9/status');

	// The run is active: status line and stop button.
	await expect(page.getByTestId('run-status')).toBeVisible();
	await expect(page.getByRole('button', { name: 'Stop', exact: true })).toBeVisible();

	// Step 1: reasoning, text and two tool calls.
	const first = page.getByTestId('assistant-message').first();
	await expect(first).toContainText("I'll make a plan and fetch the page.");
	await first.getByTestId('reasoning-toggle').click();
	await expect(first.getByTestId('reasoning')).toContainText('I will make a plan');

	const plan = page.locator('[data-testid="tool-call"][data-tool="update_plan"]');
	const fetch = page.locator('[data-testid="tool-call"][data-tool="web_fetch"]');
	await expect(plan).toHaveAttribute('data-status', 'Succeeded');
	await expect(fetch).toHaveAttribute('data-status', 'Failed');
	await expect(fetch).toContainText('http://127.0.0.1:9/status');

	// Step 2 streams: the plan checklist is pinned while the run is active.
	const answer = page.getByTestId('assistant-message').nth(1);
	await expect(answer).toHaveAttribute('data-state', 'Streaming');
	await expect(page.getByTestId('plan')).toBeVisible();
	await expect(page.getByTestId('plan-item')).toHaveCount(2);
	await expect(page.getByTestId('plan-item').first()).toHaveAttribute('data-status', 'Done');
	await page.screenshot({ path: info.outputPath('chat-streaming.png') });

	await expect(answer).toHaveAttribute('data-state', 'Sealed');
	await expect(answer.locator('table')).toBeVisible();
	await expect(answer.locator('table strong')).toHaveText('ready');
	await expect(answer.locator('.md-code')).toContainText("console.log('done');");
	await expect(answer.locator('.md-code[data-highlighted] .shiki')).toBeVisible();
	await expect(plan).toContainText('Write the summary');
	await expect(page.getByTestId('run-status')).toBeHidden();
	await expect(page.getByTestId('plan')).toBeHidden();
	await expect(page.getByRole('button', { name: 'Stop', exact: true })).toBeHidden();

	// The failed call shows its error when expanded.
	await fetch.getByRole('button').first().click();
	await expect(fetch.getByTestId('tool-call-details')).toContainText(
		'"url": "http://127.0.0.1:9/status"'
	);
	await expect(fetch.getByTestId('tool-result')).not.toBeEmpty();
	await page.screenshot({ path: info.outputPath('chat-done.png'), fullPage: true });

	// After a reload the transcript renders the same from the API.
	await page.reload();
	await expect(page.getByTestId('assistant-message')).toHaveCount(2);
	await expect(page.getByTestId('tool-call')).toHaveCount(2);
	await expect(page.getByTestId('assistant-message').nth(1).locator('table')).toBeVisible();

	// The agent page now opens the latest thread.
	const url = page.url();
	await page.goto(`/agents/${agent.id}`);
	await expect(page).toHaveURL(url);
});
