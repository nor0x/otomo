import { expect, test } from '@playwright/test';
import { signIn } from './helpers.ts';

// Spec 19 UI-13: the onboarding wizard. 01-shell checks that a fresh server opens it right after setup
// and that it can be skipped; this file walks all three steps, opened again from Settings.
const mockPort = Number(process.env.OTOMO_E2E_MOCK_PORT ?? 5291);

test('onboarding: provider, sandbox check, first agent and its chat', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/settings');
	await page.getByRole('link', { name: 'Getting started' }).click();
	await expect(page).toHaveURL(/\/onboarding$/);
	const step = page.getByTestId('onboarding-step');
	await expect(step).toHaveAttribute('data-step', '1');
	await expect(page.getByRole('button', { name: /Model provider/ })).toHaveAttribute(
		'aria-current',
		'step'
	);

	// 1. Add a provider and test it.
	await step.getByRole('button', { name: 'Add provider' }).click();
	const dialog = page.getByTestId('provider-dialog');
	await dialog.locator('label', { hasText: 'OpenAI-compatible' }).click();
	await dialog.getByLabel('Name').fill('Wizard mock');
	await dialog.getByLabel('Base URL').fill(`http://127.0.0.1:${mockPort}/v1`);
	await dialog.getByRole('button', { name: 'Test connection' }).click();
	await expect(dialog.getByTestId('provider-test-result')).toHaveAttribute('data-ok', 'true');
	await dialog.getByRole('button', { name: 'Cancel' }).click();
	const provider = page
		.getByTestId('onboarding-providers')
		.locator('li', { hasText: 'Wizard mock' });
	await expect(provider.getByRole('img', { name: 'Connection works' })).toBeVisible();
	await page.screenshot({ path: info.outputPath('onboarding-provider.png') });
	await page.getByRole('button', { name: 'Next' }).click();

	// 2. The e2e server runs the fake sandbox engine (spec 09 §9.1): the wizard reports it ready. The missing and
	// disabled guidance is the same component as Settings → Sandbox engine.
	await expect(step).toHaveAttribute('data-step', '2');
	const sandbox = page.getByTestId('sandbox-status');
	await expect(sandbox).toHaveAttribute('data-status', 'available');
	await expect(sandbox).toContainText('The sandbox engine is ready.');
	await page.getByRole('button', { name: 'Check again' }).click();
	await expect(sandbox).toHaveAttribute('data-status', 'available');
	await page.getByRole('button', { name: 'Back' }).click();
	await expect(step).toHaveAttribute('data-step', '1');
	await page.getByRole('button', { name: 'Next' }).click();
	await page.getByRole('button', { name: 'Next' }).click();

	// 3. Create the first agent from a template; its chat opens.
	await expect(step).toHaveAttribute('data-step', '3');
	await expect(page.getByRole('button', { name: 'Next' })).toHaveCount(0);
	await step.getByTestId('onboarding-template-assistant').click();
	await expect(step.getByTestId('onboarding-template-assistant')).toHaveAttribute(
		'aria-checked',
		'true'
	);
	await step.getByLabel('Name').fill('Wizard assistant');
	await page.screenshot({ path: info.outputPath('onboarding-agent.png') });
	await step.getByRole('button', { name: 'Create and open chat' }).click();

	await expect(page).toHaveURL(/\/agents\/[0-9a-f-]+\/threads\/new$/);
	await expect(page.getByLabel('Message', { exact: true })).toBeVisible();
	await expect(page.getByTestId('chat-header').getByText('Wizard assistant')).toBeVisible();
});
