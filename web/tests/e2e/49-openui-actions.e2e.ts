import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 27 OU-06: what clicks in a UI of a message do (script tests/e2e/scripts/openui-actions.json). An invalid form
// sends nothing; a double click sends one message, marked as a UI action; `javascript:` links are refused and https
// links go through the "Open link?" dialog.

declare global {
	interface Window {
		__xss?: number;
	}
}

test('openui: clicks in a message UI', async ({ page }) => {
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Scripted actions', 'openui-actions');
	const submissions: unknown[] = [];
	page.on('request', (request) => {
		if (request.method() === 'POST' && request.url().endsWith('/submissions'))
			submissions.push(request.postDataJSON());
	});

	await page.goto(`/agents/${agent.id}`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Offer choices');
	await composer.press('Enter');

	const answers = page.getByTestId('assistant-message');
	await expect(answers.first()).toHaveAttribute('data-state', 'Sealed');
	const block = answers.first().getByTestId('openui-block');
	await expect(block.getByRole('button', { name: 'Go on' })).toBeEnabled();
	const sentBefore = submissions.length;

	// A required field is empty: the form shows its error and sends nothing.
	await block.getByRole('button', { name: 'Write the report' }).click();
	await expect(block).toContainText('Required.');
	await page.waitForTimeout(400);
	expect(submissions.length).toBe(sentBefore);
	await expect(page.getByTestId('user-message')).toHaveCount(1);

	// A double click sends one message, marked as a UI action.
	await block.getByRole('button', { name: 'Go on' }).dblclick();
	const clicks = page.getByTestId('ui-action-message');
	await expect(clicks).toHaveCount(1);
	await expect(clicks.first().getByTestId('ui-action-title')).toHaveText(/Clicked\s*Go on/);
	await expect(answers).toHaveCount(2);
	await expect(answers.nth(1)).toContainText('Going on.');
	await page.waitForTimeout(400);
	await expect(clicks).toHaveCount(1);
	expect(submissions.slice(sentBefore)).toEqual([
		expect.objectContaining({
			text: 'Go on',
			mode: 'Queue',
			uiAction: expect.objectContaining({
				source: { kind: 'Message', entrySeq: 2, blockIndex: 0 },
				action: 'continue_conversation',
				label: 'Go on'
			})
		})
	]);

	// javascript: is refused; https: asks first.
	await block.getByRole('button', { name: 'Bad link' }).click();
	await page.waitForTimeout(200);
	await expect(page.getByTestId('home-open-url')).toHaveCount(0);
	expect(await page.evaluate(() => window.__xss)).toBeUndefined();
	await block.getByRole('button', { name: 'Docs' }).click();
	await expect(page.getByTestId('home-open-url-href')).toHaveText('https://example.com/docs');
	await page.getByRole('button', { name: 'Cancel' }).click();
	await expect(page.getByTestId('home-open-url')).toHaveCount(0);

	// A valid form sends its values with the message.
	await block.getByPlaceholder('Your name').fill('Ada');
	await block.getByRole('button', { name: 'Write the report' }).click();
	await expect(clicks).toHaveCount(2);
	const report = clicks.nth(1);
	await expect(report.getByTestId('ui-action-title')).toHaveText(/Submitted\s*report/);
	await report.getByTestId('ui-action-details-toggle').click();
	await expect(report.getByTestId('ui-action-details')).toContainText('Ada');
	await expect(report.getByTestId('ui-action-details')).toContainText('"orderId": 42');
	await expect(answers.nth(2)).toContainText('Writing it.');

	// The link in the bubble scrolls back to the UI.
	await report.getByTestId('ui-action-source').click();
	await expect(block).toBeInViewport();
});
