import { expect, test, type Page } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 28 CA-11: a CLI account against the fake sandbox (src/Otomo.Sandbox/Fake/FakeCliEmulator.cs emulates the
// account helper and Claude Code; the fake provider shares the account volume with the agent's sandbox). No vendor CLI
// or account is used. Add a Claude Code account and sign in, run an agent with the default account without any
// sign-in in its own sandbox, and see the limit bars the run reported. At 390 px.

async function noHorizontalOverflow(page: Page) {
	const overflow = await page.evaluate(
		() => document.documentElement.scrollWidth - document.documentElement.clientWidth
	);
	expect(overflow).toBeLessThanOrEqual(0);
}

test('CLI account: add, sign in, run an agent with it and see its limits', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 390, height: 844 });
	await signIn(page, '/settings/providers');

	// Add a Claude Code account: name, subscription, the terms, then the sign-in terminal in the account's sandbox.
	const accounts = page.getByTestId('cli-accounts');
	await accounts.getByTestId('connect-ClaudeCode').click();
	const dialog = page.getByTestId('cli-account-dialog');
	await expect(dialog.getByTestId('cli-account-cli-ClaudeCode')).toBeChecked();
	await dialog.getByTestId('cli-account-name').fill('Claude Max');
	await expect(dialog.getByTestId('cli-account-create')).toBeDisabled();
	await dialog.getByTestId('cli-account-terms').check();
	await noHorizontalOverflow(page);
	await page.screenshot({ path: info.outputPath('add-account-390.png'), fullPage: true });
	await dialog.getByTestId('cli-account-create').click();

	const terminal = page.getByTestId('cli-terminal');
	await expect(terminal).toContainText('otomo-cli-account login claude-code');
	await terminal.getByRole('button', { name: 'Close' }).click();

	const card = accounts.getByTestId('cli-account-card').filter({ hasText: 'Claude Max' });
	await expect(card).toHaveAttribute('data-status', 'SignedIn');
	await expect(card.getByTestId('cli-account-default')).toBeVisible();
	await expect(card.getByTestId('cli-account-status')).toHaveText('Signed in');

	// An external CLI agent: the account is the default sign-in; the agent signs in nowhere itself.
	const agent = await scriptedAgent(page.request, 'Account coder', 'slow', { sandbox: true });
	await page.goto(`/agents/${agent.id}/settings/harness`);
	const section = page.getByTestId('section-harness');
	await section.getByTestId('harness-ExternalCli').check();
	await expect(section.getByTestId('harness-auth-Account')).toBeChecked();
	await expect(section.getByTestId('harness-account')).toContainText('Default (Claude Max)');
	await expect(section.getByTestId('cli-terms')).toHaveCount(0);
	const saveBar = page.getByTestId('save-bar');
	await saveBar.getByRole('button', { name: 'Save' }).click();
	await expect(saveBar).toHaveCount(0);
	await expect(section.getByTestId('cli-account-summary')).toHaveAttribute(
		'data-status',
		'SignedIn'
	);
	await noHorizontalOverflow(page);
	await page.screenshot({ path: info.outputPath('harness-account-390.png'), fullPage: true });

	// A run: the account's CLI and sign-in come from its volume.
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('What is in the workspace?');
	await composer.press('Enter');
	await expect(page.getByTestId('assistant-message').last()).toContainText(
		'(fake Claude Code, no model was called)'
	);
	await expect(page.getByTestId('error-entry')).toHaveCount(0);

	// The run reported the account's limit windows: bars on its card.
	await page.goto('/settings/providers');
	const limits = card.getByTestId('cli-account-limits');
	await expect(limits.getByTestId('limit-bar')).toHaveCount(2);
	await expect(limits.locator('[data-key="five_hour"]')).toContainText('37% used');
	await expect(limits.getByRole('meter', { name: 'Weekly' })).toHaveAttribute(
		'aria-valuenow',
		'12'
	);
	await expect(card).toContainText('from a run');
	await expect(card).toContainText('Used by 1 agent');
	await noHorizontalOverflow(page);
	await page.screenshot({ path: info.outputPath('account-card-390.png'), fullPage: true });
});
