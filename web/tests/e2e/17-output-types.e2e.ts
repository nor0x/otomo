import { fileURLToPath } from 'node:url';
import { expect, test } from '@playwright/test';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 14 OT-10: Settings → Output types. Built-ins are read-only; a custom Json type gets a schema (checked while
// typing), a template and a prompt preview, and is attached to an agent in the agent editor.

const template = fileURLToPath(
	new URL('../../../tests/fixtures/outputs/release-template.zip', import.meta.url)
);
const headers = { 'X-Otomo-Client': 'web' };
const schema = `{
  "type": "object",
  "required": ["version", "summary"],
  "properties": { "version": { "type": "string" }, "summary": { "type": "string" } }
}`;

test('create a custom Json output type with a schema and attach it to an agent', async ({
	page
}, info) => {
	await signIn(page, '/settings/output-types');
	const settings = page.getByTestId('output-types-settings');
	await expect(
		settings.getByTestId('output-type-row').filter({ hasText: 'Word document' })
	).toBeVisible();

	// Built-ins are read-only.
	await settings.getByTestId('output-type-row').filter({ hasText: 'Word document' }).click();
	const editor = page.getByTestId('output-type-editor');
	await expect(editor).toContainText('Built-in output types are read-only');
	await expect(editor.getByLabel('Name')).toBeDisabled();
	await expect(editor.getByRole('button', { name: 'Save' })).toHaveCount(0);
	await expect(page.getByTestId('output-contract-preview')).toContainText('publish_artifact');
	await page.getByRole('button', { name: 'Back to output types' }).click();

	// A new Json type: the schema is checked while typing, the preview follows the draft.
	await page.getByRole('button', { name: 'New output type' }).click();
	await editor.getByLabel('Name').fill('Release notes');
	await editor.getByLabel('Kind').selectOption({ label: 'JSON' });
	await editor.getByLabel('Description').fill('Structured release notes.');
	await editor.getByLabel('Contract').fill('Summarize the release. Start from {{template.path}}.');
	await editor.getByLabel('JSON schema').fill('{ "type": ');
	await expect(editor.getByRole('alert')).toContainText('The schema is not valid JSON');
	await expect(editor.getByRole('button', { name: 'Save' })).toBeDisabled();
	await editor.getByLabel('JSON schema').fill(schema);
	await expect(editor.getByText('The schema is not valid JSON')).toHaveCount(0);
	await editor.getByLabel('Check the output against the schema').check();
	await editor.getByLabel('Retries').fill('1');
	const preview = page.getByTestId('output-contract-preview');
	await expect(preview).toContainText(
		'Produce: Release notes (json), delivered in your final answer.'
	);
	await expect(preview).toContainText('Summarize the release. Start from (no template).');
	await expect(preview).toContainText('"required": ["version", "summary"]');
	await editor.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByText('Output type saved.')).toBeVisible();
	await expect(page).toHaveURL(/\/settings\/output-types\?type=[0-9a-f-]{36}$/);
	const typeId = new URL(page.url()).searchParams.get('type')!;

	// The template: uploaded after saving; the preview names its folder.
	await editor.getByTestId('output-template-input').setInputFiles(template);
	await expect(page.getByText('Template uploaded.')).toBeVisible();
	await expect(editor.getByTestId('output-template')).toContainText('release-template.zip');
	await expect(editor.getByTestId('output-template')).toContainText(
		'~/.otomo/templates/release-notes'
	);
	await expect(preview).toContainText('Start from ~/.otomo/templates/release-notes.');
	await page.screenshot({ path: info.outputPath('output-type-editor.png'), fullPage: true });

	// Attach it to an agent; the editor shows what it adds to the prompt.
	const agent = await scriptedAgent(page.request, 'Release writer', 'slow');
	await page.goto(`/agents/${agent.id}/settings/output`);
	const section = page.getByTestId('section-output');
	await section.getByLabel('Output type').selectOption({ label: 'Release notes' });
	await expect(section.getByTestId('agent-output-preview')).toContainText(
		'Produce: Release notes (json)'
	);
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();
	const saved = (await (await page.request.get(`/api/agents/${agent.id}`, { headers })).json()) as {
		currentVersion: { config: { outputTypeId: string | null } };
	};
	expect(saved.currentVersion.config.outputTypeId).toBe(typeId);

	// The list counts the agent; the type cannot be deleted while it is used.
	await page.goto('/settings/output-types');
	await expect(
		settings.getByTestId('output-type-row').filter({ hasText: 'Release notes' })
	).toContainText('1 agent(s)');
	await settings.getByTestId('output-type-row').filter({ hasText: 'Release notes' }).click();
	await expect(editor.getByTestId('output-type-used-by')).toContainText('Release writer');
	await editor.getByRole('button', { name: 'Delete' }).click();
	await page.getByRole('dialog').getByRole('button', { name: 'Delete' }).click();
	await expect(page.getByText('This output type is used by: Release writer.')).toBeVisible();
	await expect(editor.getByLabel('Name')).toHaveValue('Release notes');
});
