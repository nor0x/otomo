import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 09 SB-13 against the fake sandbox engine (scripts/e2e-server.sh): engine page, templates with the secret
// warning, the agent's sandbox section, `/terminal` beside the chat, files and the computer page.

test('sandbox: engine, template, agent sandbox, terminal, files and computer', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1400, height: 950 });
	await signIn(page, '/settings/sandbox-engine');

	// Settings → Sandbox engine.
	await expect(page.getByTestId('sandbox-status')).toHaveAttribute('data-status', 'available');
	await expect(page.getByTestId('engine-details')).toContainText('fake');

	// Settings → Sandbox templates: the built-in default is read-only; a new template with a secret.
	await page.getByRole('link', { name: 'Sandbox templates' }).click();
	const templates = page.getByTestId('templates-settings');
	await expect(templates.getByRole('button', { name: /default/ })).toContainText('Built-in');
	await templates.getByRole('button', { name: /default/ }).click();
	await expect(page.getByText('Built-in templates cannot be changed.')).toBeVisible();
	await expect(page.getByLabel('Name', { exact: true })).toBeDisabled();
	await page.getByRole('button', { name: 'Back to templates' }).click();

	await page.getByRole('button', { name: 'New template' }).click();
	const editor = page.getByTestId('template-editor');
	await editor.getByLabel('Name', { exact: true }).fill('Go tools');
	await editor.getByLabel('Description').fill('Go for the e2e agent');
	await editor.getByLabel('Add example:').selectOption({ label: 'Go' });
	await expect(editor.getByLabel('Dockerfile fragment')).toHaveValue(/golang-go/);
	await editor.getByLabel('Setup script').fill('echo setup');
	await editor.getByRole('button', { name: 'Add secret' }).click();
	await editor.getByLabel('Secret variable name').fill('GH_TOKEN');
	await editor.getByLabel('Secret value').fill('ghp_e2e_secret_value');
	// The warning sits next to the secret picker (spec 09 §8).
	await expect(editor.getByTestId('secret-visibility-warning')).toContainText(
		'every program in the sandbox'
	);
	await editor.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByText('Template saved.')).toBeVisible();
	await expect(page).toHaveURL(/template=[0-9a-f-]{36}/);
	await expect(editor.getByLabel('Secret value')).toHaveValue('');
	await expect(editor.getByLabel('Secret value')).toHaveAttribute('placeholder', /Stored/);
	await page.screenshot({ path: info.outputPath('template-editor.png'), fullPage: true });

	await editor.getByRole('button', { name: 'Build now' }).click();
	await expect(editor.getByTestId('build-result')).toHaveText('Built');

	// The agent: turn the sandbox on with the new template, then start it from the editor.
	const agent = await scriptedAgent(page.request, 'Sandbox worker', 'slow');
	await page.goto(`/agents/${agent.id}/settings/sandbox`);
	const section = page.getByTestId('section-sandbox');
	await section.getByTestId('sandbox-enabled').check();
	await section.getByLabel('Template').selectOption({ label: 'Go tools' });
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();
	const state = section.getByTestId('sandbox-state');
	await expect(state).toHaveAttribute('data-status', 'None');
	await section.getByRole('button', { name: 'Start' }).click();
	await expect(state).toHaveAttribute('data-status', 'Running');
	await expect(section).toContainText('Template: Go tools');
	await page.screenshot({ path: info.outputPath('agent-sandbox.png'), fullPage: true });

	// Turning the sandbox on also switched on the shell and file tools (spec 06 §5.4).
	await page.goto(`/agents/${agent.id}/settings/tools`);
	for (const tool of [
		'shell',
		'read_file',
		'write_file',
		'edit_file',
		'list_files',
		'search_files'
	]) {
		await expect(page.locator(`input[data-tool="${tool}"]`)).toBeChecked();
	}
	await expect(page.locator('input[data-tool="wait"]')).not.toBeChecked();

	// `/terminal` opens the terminal beside the chat; the fake terminal echoes.
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('/terminal');
	await composer.press('Enter');
	const panel = page.getByTestId('sandbox-side-panel');
	const terminal = panel.getByTestId('terminal');
	await expect(terminal).toHaveAttribute('data-status', 'connected');
	await expect(terminal.locator('.xterm-rows')).toContainText("fake terminal 'main'");
	await terminal.locator('.xterm-screen').click();
	await page.keyboard.type('echo hello-from-e2e');
	await page.keyboard.press('Enter');
	await expect(terminal.locator('.xterm-rows')).toContainText(
		/hello-from-e2e[\s\S]*hello-from-e2e/
	);
	await page.screenshot({ path: info.outputPath('terminal-panel.png') });

	// A second session.
	await panel.getByRole('button', { name: 'New terminal session' }).click();
	await expect(panel.getByRole('button', { name: 'shell-2', exact: true })).toHaveAttribute(
		'aria-pressed',
		'true'
	);
	await expect(panel.getByTestId('terminal').locator('.xterm-rows')).toContainText(
		"fake terminal 'shell-2'"
	);

	// Files: upload, list, preview.
	await panel.getByRole('tab', { name: 'Files' }).click();
	const files = panel.getByTestId('file-browser');
	await expect(files.getByTestId('file-path')).toHaveText('/home/agent/workspace');
	await files.locator('input[type=file]').setInputFiles({
		name: 'notes.txt',
		mimeType: 'text/plain',
		buffer: Buffer.from('notes from the e2e test')
	});
	await expect(page.getByText('Uploaded 1 file.')).toBeVisible();
	await files.getByRole('button', { name: 'notes.txt', exact: true }).click();
	await expect(files.getByTestId('file-preview')).toContainText('notes from the e2e test');

	// The header's Computer button opens the computer page.
	await page.getByTestId('chat-header').getByRole('link', { name: 'Computer' }).click();
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/computer$`));
	await expect(page.getByTestId('sandbox-panel').getByTestId('sandbox-state')).toHaveAttribute(
		'data-status',
		'Running'
	);
	await expect(page.getByTestId('terminal')).toHaveAttribute('data-status', 'connected');
	await page.getByRole('link', { name: 'Ports' }).click();
	await expect(page.getByTestId('ports')).toContainText('Nothing is listening yet.');
	await page.getByRole('link', { name: 'Files' }).click();
	// The side panel stays open beside the computer page with its own file browser; this is the page's.
	await expect(
		page
			.getByRole('main')
			.getByTestId('file-browser')
			.getByRole('button', { name: 'notes.txt', exact: true })
	).toBeVisible();
	await page.screenshot({ path: info.outputPath('computer-files.png'), fullPage: true });
});
