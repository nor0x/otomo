import { expect, test } from '@playwright/test';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 15 HL-08: the chat's approval and question cards. The agent asks before `shell` (approval mode Ask) and then
// asks a multi-option question; both cards collapse to a summary once answered.

test('chat: approve a shell call and answer a multi-option question', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const agent = await scriptedAgent(page.request, 'Release helper', 'approvals', {
		approvals: true,
		sandbox: true,
		builtins: ['ask_user', 'shell']
	});
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Run the tests and deploy.');
	await composer.press('Enter');

	// The approval card shows the exact command, the reason and the remember options.
	const approval = page.locator('[data-testid="input-card"][data-kind="Approval"]');
	await expect(approval).toHaveAttribute('data-status', 'pending');
	await expect(approval.getByTestId('approval-command')).toHaveText('$ npm test');
	await expect(approval).toContainText('Policy: ask before write tools.');
	await expect(approval.getByTestId('approve-thread')).toBeVisible();
	await expect(approval).toContainText('shell(npm test)');
	await expect(page.locator('[data-testid="tool-call"][data-tool="shell"]')).toHaveAttribute(
		'data-status',
		'AwaitingApproval'
	);
	await page.screenshot({ path: info.outputPath('approval-card.png') });
	await approval.getByTestId('approve').click();
	await expect(approval).toHaveAttribute('data-status', 'resolved');
	await expect(approval.getByTestId('input-summary')).toHaveText('Approved');
	await expect(page.locator('[data-testid="tool-call"][data-tool="shell"]')).toHaveAttribute(
		'data-status',
		'Succeeded'
	);

	// The question card: markdown prompt, checkboxes for a multi-select question.
	const question = page.locator('[data-testid="input-card"][data-kind="Question"]');
	await expect(question).toHaveAttribute('data-status', 'pending');
	await expect(question.locator('strong')).toHaveText('deploy');
	await expect(question.getByTestId('free-text')).toHaveCount(0);
	await question.getByTestId('option-eu').click();
	await question.getByTestId('option-asia').click();
	await expect(question.getByTestId('option-eu')).toHaveAttribute('aria-checked', 'true');
	await page.screenshot({ path: info.outputPath('question-card.png') });
	await question.getByTestId('submit-answer').click();

	await expect(question).toHaveAttribute('data-status', 'resolved');
	await expect(question.getByTestId('input-summary')).toHaveText('Europe · Asia');
	await expect(page.getByText('All set: deploying to the regions you picked.')).toBeVisible();
	await page.screenshot({ path: info.outputPath('answered.png') });

	// After a reload the cards are still collapsed with their summaries.
	await page.reload();
	await expect(page.locator('[data-testid="input-card"][data-status="resolved"]')).toHaveCount(2);
});

// Spec 15 HL-10: the approval part of Tools & approvals with the pattern tester on the unsaved draft.
test('agent editor: approval lists and the pattern tester', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 1000 });
	await signIn(page, '/');
	const agent = await scriptedAgent(page.request, 'Policy tester', 'approvals', {
		approvals: true
	});
	await page.goto(`/agents/${agent.id}/settings/tools`);
	const approvals = page.getByTestId('approval-settings');
	await expect(approvals.getByRole('radio', { name: /^Ask / })).toBeChecked();

	await approvals.getByRole('button', { name: 'Add allow pattern' }).click();
	await approvals.getByLabel('Allow pattern 1').fill('shell(git status*)');
	await approvals.getByRole('button', { name: 'Add block pattern' }).click();
	await approvals.getByLabel('Block pattern 1').fill('shell(rm *)');

	// The tester uses the unsaved draft: a chained command with a blocked part is denied.
	const tester = page.getByTestId('approval-tester');
	await tester.getByLabel('Tool').fill('shell');
	await tester.getByLabel('Command').fill('git status && rm -rf build');
	await tester.getByRole('button', { name: 'Test' }).click();
	await expect(tester.getByTestId('approval-decision')).toHaveText('Denied');
	await expect(tester.getByTestId('approval-rule')).toHaveText('shell(rm *)');

	await tester.getByLabel('Command').fill('git status -s');
	await tester.getByRole('button', { name: 'Test' }).click();
	await expect(tester.getByTestId('approval-decision')).toHaveText('Runs');
	await expect(tester.getByTestId('approval-rule')).toHaveText('shell(git status*)');

	await approvals.getByRole('radio', { name: /^Auto / }).check();
	await tester.getByLabel('Command').fill('make deploy');
	await tester.getByRole('button', { name: 'Test' }).click();
	await expect(tester.getByTestId('approval-decision')).toHaveText('Auto-approver');
	await page.screenshot({ path: info.outputPath('approval-settings.png'), fullPage: true });

	// Saving keeps the lists as a new version.
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();
	await page.reload();
	await expect(approvals.getByLabel('Block pattern 1')).toHaveValue('shell(rm *)');
	await expect(approvals.getByRole('radio', { name: /^Auto / })).toBeChecked();
});
