import { expect, test } from './fixtures.ts';

// Spec 04 MP-10: add an OpenAI-compatible connection pointing at the mock provider, test it, see its models.
// Runs after 01-shell, which created the owner account.
const owner = { email: 'ada@example.com', password: 'analytical engine' };
const mockPort = Number(process.env.OTOMO_E2E_MOCK_PORT ?? 5291);

test('add an OpenAI-compatible provider, test it and see its models', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await page.goto('/login?next=%2Fsettings%2Fproviders');
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page).toHaveURL(/\/settings\/providers$/);

	const settings = page.getByTestId('providers-settings');
	await expect(settings.getByText('No model providers yet')).toBeVisible();
	await settings.getByRole('button', { name: 'Add provider' }).last().click(); // the empty state's button; the header's opens a menu

	const dialog = page.getByTestId('provider-dialog');
	await dialog.locator('label', { hasText: 'OpenAI-compatible' }).click();
	await expect(dialog.getByRole('radio', { name: 'OpenAI-compatible' })).toBeChecked();
	await dialog.getByLabel('Name').fill('Mock server');
	await dialog.getByLabel('Base URL').fill(`http://127.0.0.1:${mockPort}/v1`);
	await dialog.getByRole('button', { name: 'Test connection' }).click();

	const result = dialog.getByTestId('provider-test-result');
	await expect(result).toHaveAttribute('data-ok', 'true');
	await expect(result).toContainText('2 models found');
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	await expect(dialog).toBeHidden();

	const row = settings.getByTestId('provider-row');
	await expect(row).toHaveCount(1);
	await expect(row).toContainText('Mock server');
	await expect(row.getByTestId('provider-status')).toHaveAttribute('data-status', 'ok');

	await row.getByRole('button', { name: 'Models (2)' }).click();
	const models = row.getByTestId('model-row');
	await expect(models).toHaveCount(2);
	await expect(models.filter({ hasText: 'mock-chat' })).toBeVisible();
	await expect(models.filter({ hasText: 'mock-embed' })).toBeVisible();

	await page.screenshot({
		path: info.outputPath('providers.png'),
		fullPage: true,
		animations: 'disabled'
	});

	// Hiding a model removes it from pickers and the connection's count.
	await row.getByRole('checkbox', { name: 'Show mock-embed in model pickers' }).uncheck();
	await expect(row.getByRole('button', { name: 'Models (1)' })).toBeVisible();

	// The connection survives a reload.
	await page.reload();
	await expect(settings.getByTestId('provider-row')).toContainText('Mock server');
});

// Spec 33 MI-04: a Mistral connection at a custom URL (the mock server answers like Mistral's /v1/models).
test('add a Mistral provider at a custom URL and see its models', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await page.goto('/login?next=%2Fsettings%2Fproviders');
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page).toHaveURL(/\/settings\/providers$/);

	const settings = page.getByTestId('providers-settings');
	await settings.getByTestId('providers-add').click();
	await page.getByRole('menuitem', { name: 'API provider' }).click();

	const dialog = page.getByTestId('provider-dialog');
	await dialog.locator('label', { hasText: 'Mistral' }).click();
	await expect(dialog.getByRole('radio', { name: 'Mistral' })).toBeChecked();
	await expect(dialog.getByRole('radio', { name: 'Global' })).toBeChecked();
	await expect(dialog.getByLabel('Base URL')).toHaveCount(0);
	await expect(dialog.getByText(/draw on its API allowance first/)).toBeVisible();

	await dialog.locator('label', { hasText: 'EU' }).click();
	await expect(dialog.getByTestId('mistral-region-hint')).toContainText('Costs 10% more');

	await dialog.locator('label', { hasText: 'Custom URL' }).click();
	await dialog.getByLabel('Name').fill('Mistral via proxy');
	await dialog.getByLabel('Base URL').fill(`http://127.0.0.1:${mockPort}/v1`);
	await dialog.getByLabel('API key').fill('mistral-e2e-key-1234567890');
	await dialog.getByRole('button', { name: 'Test connection' }).click();

	const result = dialog.getByTestId('provider-test-result');
	await expect(result).toHaveAttribute('data-ok', 'true');
	await expect(result).toContainText('2 models found');
	await dialog.getByRole('button', { name: 'Cancel' }).click();

	const row = settings.getByTestId('provider-row').filter({ hasText: 'Mistral via proxy' });
	await expect(row.getByTestId('provider-status')).toHaveAttribute('data-status', 'ok');
	await row.getByRole('button', { name: 'Models (2)' }).click();
	await expect(row.getByTestId('model-row').filter({ hasText: 'mock-chat' })).toBeVisible();
	await expect(row.getByTestId('model-row').filter({ hasText: 'mock-embed' })).toBeVisible();

	// Editing shows the custom URL again.
	await row.getByRole('button', { name: 'Edit Mistral via proxy', exact: true }).click();
	await expect(dialog.getByRole('radio', { name: 'Custom URL' })).toBeChecked();
	await expect(dialog.getByLabel('Base URL')).toHaveValue(`http://127.0.0.1:${mockPort}/v1`);
});
