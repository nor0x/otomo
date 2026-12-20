import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 27 OU-09 (script tests/e2e/scripts/openui-question.json): an `ask_user` question with a form as its UI. The form
// answers the question, the tool result carries its values and the run goes on; any other answer is refused (422).

const headers = { 'X-Otomo-Client': 'e2e' };

test('openui: a question answered by its form', async ({ page }) => {
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Scripted asker', 'openui-question', {
		ui: true
	});

	await page.goto(`/agents/${agent.id}`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Send the report');
	await composer.press('Enter');
	await page.waitForURL(/\/threads\/[0-9a-f-]{36}$/);
	const threadId = page.url().split('/').pop()!;

	const card = page.locator('[data-testid="input-card"][data-status="pending"]');
	await expect(card).toContainText('Where should I send the report?');
	const ui = card.getByTestId('question-ui');
	await expect(ui.getByRole('button', { name: 'Send' })).toBeEnabled();
	// The UI answers it: no submit button and no free text.
	await expect(card.getByTestId('submit-answer')).toHaveCount(0);
	await expect(card.getByTestId('free-text')).toHaveCount(0);

	// Text instead of the UI is refused.
	const requests = (await (
		await page.request.get(`/api/input-requests?status=Pending&threadId=${threadId}`, { headers })
	).json()) as { items: { id: string }[] };
	const refused = await page.request.post(`/api/input-requests/${requests.items[0].id}/answer`, {
		headers,
		data: { response: { text: 'me@example.com' } }
	});
	expect(refused.status()).toBe(422);
	expect(((await refused.json()) as { errorCode: string }).errorCode).toBe('ui_answer_invalid');

	// In the inbox list the form opens on demand.
	await page.goto('/inbox');
	const item = page
		.getByTestId('inbox-item')
		.filter({ hasText: 'Where should I send the report?' });
	await expect(item.getByTestId('question-ui')).toHaveCount(0);
	await item.getByTestId('show-question-ui').click();
	await expect(item.getByTestId('question-ui').getByRole('button', { name: 'Send' })).toBeVisible();
	await page.goto(`/agents/${agent.id}/threads/${threadId}`);
	await expect(ui.getByRole('button', { name: 'Send' })).toBeEnabled();

	// An empty required field sends nothing; a filled one answers.
	await ui.getByRole('button', { name: 'Send' }).click();
	await expect(ui).toContainText('Required.');
	await ui.getByPlaceholder('you@example.com').fill('ada@example.com');
	await ui.getByRole('button', { name: 'Send' }).click();

	await expect(page.getByText('Sending it there.')).toBeVisible();
	await expect(page.locator('[data-testid="input-card"][data-status="pending"]')).toHaveCount(0);
	const entries = (await (
		await page.request.get(`/api/threads/${threadId}/entries?limit=100`, { headers })
	).json()) as { items: { type: string; payload: { content: { json?: unknown }[] } }[] };
	const result = entries.items.find((e) => e.type === 'tool.result')!;
	expect(result.payload.content.find((c) => c.json)?.json).toEqual(
		expect.objectContaining({
			label: 'Send',
			message: 'Send it',
			formName: 'dest',
			formState: { dest: { email: expect.objectContaining({ value: 'ada@example.com' }) } },
			context: { report: 7 }
		})
	);
});
