import { expect, test } from '@playwright/test';
import { mcpFixturePort } from '../../playwright.config.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 13 MC-09: Settings → MCP servers against the in-process HTTP MCP fixture (started next to the mock provider):
// add a server with a secret header, test it, import a client config, bind tools to an agent with an approval
// override, run an MCP tool and answer an elicitation in the chat, and the "Use otomo from other apps" page.

const fixtureUrl = `http://127.0.0.1:${mcpFixturePort}/mcp`;

test('MCP servers: add, test, import, bind to an agent and use in a chat', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 1000 });
	await signIn(page, '/settings/mcp');
	const settings = page.getByTestId('mcp-settings');
	await expect(settings).toContainText('No MCP servers yet');

	// Add an HTTP server with a plain and a secret header.
	await settings.getByRole('button', { name: 'Add server' }).click();
	const dialog = page.getByTestId('mcp-server-dialog');
	await dialog.getByLabel('Name', { exact: true }).fill('fixture');
	await dialog.getByLabel('URL').fill(fixtureUrl);
	await dialog.getByTestId('mcp-headers').getByRole('button', { name: 'Add' }).click();
	await dialog.getByTestId('mcp-headers').getByLabel('Name').fill('X-Team');
	await dialog.getByTestId('mcp-headers').getByLabel('Value').fill('blue');
	await dialog.getByTestId('mcp-secret-headers').getByRole('button', { name: 'Add' }).click();
	await dialog.getByTestId('mcp-secret-headers').getByLabel('Name').fill('X-Api-Key');
	await dialog.getByTestId('mcp-secret-headers').getByLabel('Value').fill('api-key-000111222');
	await page.screenshot({ path: info.outputPath('mcp-add.png') });
	await dialog.getByRole('button', { name: 'Save' }).click();
	await expect(dialog).toBeHidden();

	const row = settings.locator('[data-server="fixture"]');
	await expect(row.getByTestId('mcp-status')).toHaveText('Connected');
	await expect(row).toContainText('9 tools');

	// Test lists the tools with their risk and hints.
	await row.getByRole('button', { name: 'Test' }).click();
	const test = page.getByTestId('mcp-test-dialog');
	await expect(test.getByTestId('mcp-test-ok')).toContainText('otomo-http-fixture');
	await expect(test.locator('[data-tool="delete_item"]')).toContainText('Destructive');
	await expect(test.locator('[data-tool="echo"]')).toContainText('readOnly');
	await expect(test.locator('[data-tool="echo"]')).toContainText('mcp__fixture__echo');
	await page.screenshot({ path: info.outputPath('mcp-test.png') });
	await test.getByRole('button', { name: 'Close' }).click();

	// Editing never shows the stored secret.
	await row.getByRole('button', { name: 'Edit fixture' }).click();
	const secretValue = dialog.getByTestId('mcp-secret-headers').getByLabel('Value');
	await expect(secretValue).toHaveValue('');
	await expect(secretValue).toHaveAttribute('placeholder', /Stored/);
	await expect(page.locator('body')).not.toContainText('api-key-000111222');
	await dialog.getByRole('button', { name: 'Cancel' }).click();

	// Import a client config: the token-like env var becomes a secret.
	await settings.getByRole('button', { name: 'Import JSON' }).click();
	const importer = page.getByTestId('mcp-import-dialog');
	await importer.getByLabel('JSON').fill(
		JSON.stringify({
			mcpServers: {
				files: {
					command: 'npx',
					args: ['-y', '@modelcontextprotocol/server-filesystem'],
					env: { API_TOKEN: 'tok-123456789' }
				}
			}
		})
	);
	await importer.getByRole('button', { name: 'Import' }).click();
	await expect(importer).toBeHidden();
	const files = settings.locator('[data-server="files"]');
	await expect(files).toContainText('Stdio');
	await expect(files).toContainText('npx -y @modelcontextprotocol/server-filesystem');
	await page.screenshot({ path: info.outputPath('mcp-list.png'), fullPage: true });

	// Bind two tools to an agent and make one always ask.
	const agent = await scriptedAgent(page.request, 'MCP user', 'mcp');
	await page.goto(`/agents/${agent.id}/settings/mcp`);
	const section = page.getByTestId('section-mcp');
	await section.getByRole('checkbox', { name: 'fixture', exact: true }).check();
	const tools = section.getByTestId('mcp-tool-rows');
	await tools.getByRole('checkbox', { name: 'All tools' }).uncheck();
	await tools.getByRole('checkbox', { name: 'echo', exact: true }).check();
	await tools.getByRole('checkbox', { name: 'ask', exact: true }).check();
	await tools.getByLabel('Approval for set_value').selectOption('AlwaysAsk');
	await page.screenshot({ path: info.outputPath('agent-mcp.png'), fullPage: true });
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();

	const saved = (await (await page.request.get(`/api/agents/${agent.id}`)).json()) as {
		currentVersion: {
			config: { mcpServers: { allowedTools: string[] }[]; tools: { overrides: object } };
		};
	};
	expect(saved.currentVersion.config.mcpServers[0].allowedTools).toEqual(['echo', 'ask']);
	expect(saved.currentVersion.config.tools.overrides).toEqual({
		mcp__fixture__set_value: 'AlwaysAsk'
	});

	// In a chat: the MCP tool runs, and the server's elicitation becomes a question card.
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Use the MCP server.');
	await composer.press('Enter');
	await expect(
		page.locator('[data-testid="tool-call"][data-tool="mcp__fixture__echo"]')
	).toHaveAttribute('data-status', 'Succeeded');
	const question = page.locator('[data-testid="input-card"][data-kind="Question"]');
	await expect(question).toHaveAttribute('data-status', 'pending');
	await expect(question).toContainText('The MCP server fixture asks:');
	await expect(question).toContainText('Favourite fruit?');
	await question.getByTestId('schema-form').locator('input').first().fill('mango');
	await page.screenshot({ path: info.outputPath('mcp-elicitation.png') });
	await question.getByTestId('submit-answer').click();
	await expect(question).toHaveAttribute('data-status', 'resolved');
	await expect(page.getByText('Thanks, noted.')).toBeVisible();
	await expect(
		page.locator('[data-testid="tool-call"][data-tool="mcp__fixture__ask"]')
	).toHaveAttribute('data-status', 'Succeeded');

	// Use otomo from other apps.
	await page.goto('/settings/other-apps');
	await expect(page.getByTestId('mcp-endpoint')).toHaveText(/\/mcp$/);
	await expect(page.getByTestId('other-apps-settings')).toContainText('Bearer <device token>');
	await page.screenshot({ path: info.outputPath('other-apps.png'), fullPage: true });
});
