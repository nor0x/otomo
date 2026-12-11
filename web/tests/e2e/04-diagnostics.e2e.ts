import { expect, test } from '@playwright/test';

// Spec 07 §7: Settings → Diagnostics lists open durable tasks. The e2e server has none at rest.
// Runs after 01-shell, which created the owner account.
const owner = { email: 'ada@example.com', password: 'analytical engine' };

test('diagnostics shows the open background tasks', async ({ page }) => {
	await page.goto('/login?next=%2Fsettings%2Fdiagnostics');
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page).toHaveURL(/\/settings\/diagnostics$/);

	const panel = page.getByTestId('diagnostics-tasks');
	await expect(panel.getByRole('heading', { name: 'Background tasks' })).toBeVisible();
	await expect(panel.getByText('No open tasks')).toBeVisible();
	await expect(page.getByRole('link', { name: 'Diagnostics' })).toHaveAttribute(
		'aria-current',
		'page'
	);
});
