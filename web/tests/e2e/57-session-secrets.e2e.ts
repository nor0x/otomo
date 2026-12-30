import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 30 SS-08: the agent asks for a session secret, the user provides it in the card, the next shell command gets
// it as a variable, and the value never shows up in the page or the thread's entries.

const headers = { 'X-Otomo-Client': 'e2e' };
const value = 'ghp_e2eS3ss10nT0ken0123456789';

test('chat: provide a session secret, use it in the shell, forget it', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const agent = await scriptedAgent(page.request, 'Pusher', 'session-secrets', {
		sandbox: true,
		builtins: ['request_secret', 'shell']
	});
	await page.goto(`/agents/${agent.id}`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Push the fix.');
	await composer.press('Enter');
	await page.waitForURL(/\/threads\/[0-9a-f-]{36}$/);
	const threadId = page.url().split('/').pop()!;

	// The card: the name, the agent's reason, the hosts and a password field.
	const card = page.locator('[data-testid="input-card"][data-kind="Secret"]');
	await expect(card).toHaveAttribute('data-status', 'pending');
	await expect(card.getByTestId('secret-name')).toHaveText('GITHUB_TOKEN');
	await expect(card).toContainText('The agent says');
	await expect(card.getByTestId('secret-hosts')).toContainText('api.github.com');
	const field = card.getByTestId('secret-value');
	await expect(field).toHaveAttribute('type', 'password');
	await field.fill(value);
	await page.screenshot({ path: info.outputPath('secret-card.png') });
	await card.getByTestId('secret-provide').click();

	// The card collapses, the shell command sees the variable, and its output shows only the marker.
	await expect(card).toHaveAttribute('data-status', 'resolved');
	await expect(card.getByTestId('input-summary')).toContainText('Provided GITHUB_TOKEN');
	await expect(page.locator('[data-testid="tool-call"][data-tool="shell"]')).toHaveAttribute(
		'data-status',
		'Succeeded'
	);
	await expect(page.getByText('The token is set; pushing now.')).toBeVisible();
	const entries = await (
		await page.request.get(`/api/threads/${threadId}/entries?limit=100`, { headers })
	).text();
	expect(entries).toContain('[secret:GITHUB_TOKEN]');
	expect(entries).not.toContain(value);
	expect(await page.content()).not.toContain(value);

	// The header's key badge opens the conversation's secrets; Forget removes it and the badge goes away.
	const badge = page.getByTestId('session-secrets-badge');
	await expect(badge).toBeVisible();
	await badge.click();
	const dialog = page.getByRole('dialog');
	await expect(dialog).toContainText('GITHUB_TOKEN');
	await expect(dialog).toContainText('api.github.com');
	await page.screenshot({ path: info.outputPath('secrets-dialog.png') });
	await dialog.getByTestId('session-secret-forget').click();
	await expect(dialog).toContainText('No session secrets in this conversation.');
	await page.keyboard.press('Escape');
	await expect(badge).toHaveCount(0);

	// After a reload the card stays collapsed and the value is nowhere.
	await page.reload();
	await expect(card).toHaveAttribute('data-status', 'resolved');
	expect(await page.content()).not.toContain(value);
});
