import { fileURLToPath } from 'node:url';
import { expect, test } from '@playwright/test';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 12 SK-06: the skill library, importing a fixture skill with its SKILL.md shown first, editing the
// description (a new version), attaching the skill to an agent, and the read-only built-ins.

const fixture = fileURLToPath(
	new URL('../../../tests/fixtures/skills/pdf-report.zip', import.meta.url)
);

test('import a skill, edit its description and attach it to an agent', async ({ page }, info) => {
	await signIn(page, '/skills');
	// Built-ins are seeded.
	await expect(page.getByTestId('skill-card').filter({ hasText: 'docx' })).toContainText(
		'Built-in'
	);

	await page.getByRole('button', { name: 'Import' }).click();
	const dialog = page.getByTestId('import-skill-dialog');
	await dialog.getByTestId('skill-file').setInputFiles(fixture);
	await expect(dialog.getByTestId('skill-preview-md')).toContainText('# PDF report');
	await expect(dialog).toContainText('scripts/build.py *');
	await expect(dialog).toContainText('import only skills you trust');
	await page.screenshot({ path: info.outputPath('skill-import.png') });
	await dialog.getByTestId('skill-import-confirm').click();

	await expect(page).toHaveURL(/\/skills\/[0-9a-f-]{36}$/);
	const editor = page.getByTestId('skill-editor');
	await expect(editor.getByTestId('skill-source')).toHaveText('Imported');
	await expect(editor).toContainText('Version 1');
	await expect(editor.getByTestId('skill-md-preview')).toContainText('PDF report');
	await editor.getByRole('button', { name: 'build.py' }).click();
	await expect(editor.getByTestId('skill-file-content')).toHaveValue(/reportlab|print/);

	// A new description is a new version; SKILL.md follows.
	await editor
		.getByTestId('skill-description')
		.fill('Builds styled PDF reports. Use when asked for a PDF report.');
	await editor.getByTestId('skill-save-description').click();
	await expect(page.getByText('Saved as a new version.')).toBeVisible();
	await expect(editor).toContainText('Version 2');
	await editor.getByRole('button', { name: 'SKILL.md' }).click();
	await editor.getByRole('button', { name: 'Edit' }).click();
	await expect(editor.getByTestId('skill-file-content')).toHaveValue(
		/description: Builds styled PDF reports\./
	);
	await page.screenshot({ path: info.outputPath('skill-editor.png'), fullPage: true });

	// Attach it to an agent (it has scripts, so the agent needs its sandbox).
	const agent = await scriptedAgent(page.request, 'Report writer', 'slow', { sandbox: true });
	await page.goto(`/agents/${agent.id}/settings/skills`);
	const section = page.getByTestId('section-skills');
	await section.getByRole('checkbox', { name: 'pdf-report' }).check();
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();
	await page.screenshot({ path: info.outputPath('agent-skills.png'), fullPage: true });

	await page.goto('/skills');
	await expect(page.getByTestId('skill-card').filter({ hasText: 'pdf-report' })).toContainText(
		'Used by 1 agent(s)'
	);
	await page.getByTestId('skill-card').filter({ hasText: 'pdf-report' }).click();
	await expect(page.getByTestId('skill-used-by')).toContainText('Report writer');
});

test('built-in skills are read-only and can be duplicated', async ({ page }) => {
	await signIn(page, '/skills');
	await page.getByTestId('skill-card').filter({ hasText: 'vega-lite-chart' }).click();
	const editor = page.getByTestId('skill-editor');
	await expect(editor.getByTestId('skill-read-only')).toBeVisible();
	await expect(editor.getByTestId('skill-description')).toHaveAttribute('readonly', '');
	await expect(editor.getByRole('button', { name: 'Delete' })).toHaveCount(0);

	await editor.getByRole('button', { name: 'Duplicate' }).click();
	await page.getByLabel('Name').fill('team-charts');
	await page.getByRole('dialog').getByRole('button', { name: 'Duplicate' }).click();
	await expect(page.getByText('Created team-charts.')).toBeVisible();
	await expect(page.getByTestId('skill-source')).toHaveText('Written here');
	await expect(page.getByTestId('skill-description')).not.toHaveAttribute('readonly', '');
});
