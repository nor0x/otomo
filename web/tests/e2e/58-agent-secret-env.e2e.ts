import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 32 AE-05: set a secret variable in the agent's settings, the next shell command gets it, and the value never
// shows up in the page or the thread's entries.

const headers = { 'X-Otomo-Client': 'e2e' };
const value = 'ghp_e2eAg3ntVar1able0123456789';

test('agent settings: a secret variable reaches the shell, never the chat', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const created = await page.request.post('/api/secrets', {
		headers,
		data: { name: 'GitHub token', value, kind: 'Token' }
	});
	expect(created.status()).toBe(201);
	const agent = await scriptedAgent(page.request, 'Variable pusher', 'agent-secret-env', {
		sandbox: true,
		builtins: ['shell']
	});

	// Sandbox & browser → Secret environment variables: a name and the secret, then save.
	await page.goto(`/agents/${agent.id}/settings/sandbox`);
	const editor = page.getByTestId('secret-env');
	await editor.getByTestId('secret-env-add').click();
	await editor.getByTestId('secret-env-name').fill('GITHUB_TOKEN');
	await editor.getByTestId('secret-env-secret').selectOption({ label: 'GitHub token (••••6789)' });
	await page.screenshot({ path: info.outputPath('secret-env.png'), fullPage: true });
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();

	// Settings → Secrets says where it is used and links back to the section.
	await page.goto('/settings/secrets');
	const usage = page
		.locator('[data-testid="secret-row"][data-name="GitHub token"]')
		.getByTestId('secret-usage');
	await expect(usage).toContainText('Variable pusher');
	await expect(usage).toHaveAttribute('href', `/agents/${agent.id}/settings/sandbox`);

	// The next shell command gets the variable; its output shows only the marker.
	await page.goto(`/agents/${agent.id}`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Is the token there?');
	await composer.press('Enter');
	await page.waitForURL(/\/threads\/[0-9a-f-]{36}$/);
	const threadId = page.url().split('/').pop()!;
	await expect(page.locator('[data-testid="tool-call"][data-tool="shell"]')).toHaveAttribute(
		'data-status',
		'Succeeded'
	);
	await expect(page.getByText('The token from my settings is set.')).toBeVisible();
	const entries = await (
		await page.request.get(`/api/threads/${threadId}/entries?limit=100`, { headers })
	).text();
	expect(entries).toContain('[secret:GITHUB_TOKEN]');
	expect(entries).not.toContain(value);
	expect(await page.content()).not.toContain(value);

	// Conversation → Secrets lists it under "From the agent's settings".
	await page.getByRole('button', { name: 'Chat actions' }).click();
	await page.getByRole('menuitem', { name: 'Secrets' }).click();
	const list = page.getByTestId('agent-secrets');
	await expect(list).toContainText('GITHUB_TOKEN');
	await expect(list.getByTestId('agent-secrets-settings')).toHaveAttribute(
		'href',
		`/agents/${agent.id}/settings/sandbox`
	);
	expect(await page.content()).not.toContain(value);
});
