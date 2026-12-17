import { expect, test } from './fixtures.ts';

// Spec 05 AG-07: create an agent from a template, change its instructions, save, see version 2 in History,
// restore version 1. Runs after 01-shell (owner account) and 02-providers (a model connection).
const owner = { email: 'ada@example.com', password: 'analytical engine' };

test('create an agent from a template, edit it and restore an old version', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await page.goto('/login?next=%2Fagents');
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page).toHaveURL(/\/agents$/);
	await expect(page.getByText('No agents yet')).toBeVisible();

	await page.getByRole('link', { name: 'New agent' }).first().click();
	await expect(page).toHaveURL(/\/agents\/new$/);
	await page.getByTestId('template-assistant').click();
	await page.getByLabel('Name').fill('Ada’s helper');
	await page.getByRole('button', { name: 'Create agent' }).click();

	// Create opens the new agent's chat (spec 23 §7.5); its settings are one step away.
	await expect(page).toHaveURL(/\/agents\/[0-9a-f-]+\/threads\/new$/);
	await expect(page.getByTestId('agent-greeting')).toContainText("Hi, I'm Ada’s helper.");
	await page.goto(page.url().replace(/\/threads\/new$/, '/settings'));
	await expect(page).toHaveURL(/\/agents\/[0-9a-f-]+\/settings$/);
	await expect(page.getByLabel('Slug')).toHaveValue('ada-s-helper');
	await expect(page.getByText('Version 1')).toBeVisible();

	await page.screenshot({ path: info.outputPath('agent-general.png'), fullPage: true });
	await page.getByRole('link', { name: 'Instructions' }).click();
	await expect(page).toHaveURL(/\/settings\/instructions$/);
	const instructions = page.getByLabel('Instructions', { exact: true });
	const original = await instructions.inputValue();
	expect(original.length).toBeGreaterThan(0);
	await instructions.fill('Answer in haiku for {{team}}.');
	await page.getByRole('button', { name: 'Add variable' }).click();
	await page.getByLabel('Variable name').fill('team');
	await page.getByLabel('Value', { exact: true }).fill('the analysts');
	await page.getByRole('tab', { name: 'Preview' }).click();
	await expect(page.getByTestId('instructions-preview')).toHaveText(
		'Answer in haiku for the analysts.'
	);

	// Leaving with unsaved changes asks first.
	await page.getByTestId('agent-space-header').locator('[data-tab="chat"]').click();
	await expect(page.getByRole('dialog', { name: 'Discard unsaved changes?' })).toBeVisible();
	await page.getByRole('button', { name: 'Keep editing' }).click();

	const saveBar = page.getByTestId('save-bar');
	await page.screenshot({ path: info.outputPath('agent-instructions.png') });
	await saveBar.getByLabel('Change note (optional)').fill('Haiku mode');
	await saveBar.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByText('Saved as version 2')).toBeVisible();
	await expect(saveBar).toBeHidden();

	await page.getByRole('link', { name: 'History' }).click();
	const versions = page.getByTestId('version-list');
	await expect(versions.locator('[data-version]')).toHaveCount(2);
	await expect(versions.locator('[data-version="2"]')).toContainText('Haiku mode');
	await expect(versions.locator('[data-version="2"]')).toContainText('Current');

	const v1 = versions.locator('[data-version="1"]');
	await v1.getByRole('button', { name: 'Compare with current' }).click();
	const diff = page.getByTestId('version-diff');
	await expect(diff).toContainText('Answer in haiku for {{team}}.');
	await expect(diff.locator('[data-kind="changed"]').first()).toBeVisible();
	await page.screenshot({ path: info.outputPath('agent-history.png'), fullPage: true });

	await v1.getByRole('button', { name: 'Restore' }).click();
	await page.getByRole('dialog').getByRole('button', { name: 'Restore' }).click();
	await expect(page.getByText('Version 1 restored')).toBeVisible();
	await expect(versions.locator('[data-version]')).toHaveCount(3);
	await expect(versions.locator('[data-version="3"]')).toContainText('Restored version 1');

	await page.getByRole('link', { name: 'Instructions' }).click();
	await expect(page.getByLabel('Instructions', { exact: true })).toHaveValue(original);

	// The list (behind the Library, spec 23 §7.7) shows the new agent.
	await page.getByTestId('rail').getByRole('button', { name: 'Library' }).click();
	await page.getByRole('menuitem', { name: 'Agents' }).click();
	await expect(page.getByTestId('agent-card')).toHaveCount(1);
	await expect(page.getByTestId('agent-card')).toContainText('@ada-s-helper');
});
