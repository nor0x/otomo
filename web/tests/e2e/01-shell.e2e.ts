import { expectAccessible } from './axe.ts';
import { expect, test, type Page } from './fixtures.ts';

// One server per run (see playwright.config.ts): tests run in order and share its owner account.
test.describe.configure({ mode: 'serial' });

const owner = { name: 'Ada Lovelace', email: 'ada@example.com', password: 'analytical engine' };

async function signIn(page: Page) {
	await page.goto('/login');
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page.getByTestId('greeting')).toContainText(owner.name);
}

test('setup → sign out → login → overview', async ({ page }) => {
	await page.goto('/agents');
	await expect(page).toHaveURL(/\/setup$/);
	// Only a fresh server shows the setup page, so its accessibility check (spec 19 UI-14) runs here.
	await expectAccessible(page, '/setup');

	await page.getByLabel('Your name').fill(owner.name);
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password', { exact: true }).fill(owner.password);
	await page.getByLabel('Repeat password').fill(owner.password);
	await page.getByRole('button', { name: 'Create account' }).click();

	// A fresh workspace opens the onboarding wizard (spec 19 UI-13; walked through in 09-onboarding).
	await expect(page).toHaveURL(/\/onboarding$/);
	await expect(page.getByTestId('onboarding-step')).toHaveAttribute('data-step', '1');
	await page.getByRole('link', { name: 'Skip for now' }).click();
	await expect(page).toHaveURL(/\/$/);
	await expect(page.getByTestId('greeting')).toHaveText(
		new RegExp(`^Good (morning|afternoon|evening), ${owner.name}$`)
	);
	await expect(page.getByTestId('connection-indicator').first()).toHaveAttribute(
		'data-status',
		'connected'
	);

	await page.getByRole('button', { name: 'Sign out' }).click();
	await expect(page).toHaveURL(/\/login$/);

	await page.goto('/settings');
	await expect(page).toHaveURL(/\/login\?next=%2Fsettings$/);
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill('wrong password');
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page.getByRole('alert')).toContainText('wrong');

	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page).toHaveURL(/\/settings$/);
	await expect(page.getByRole('heading', { name: 'Settings', level: 1 })).toBeVisible();
});

for (const { width, layout } of [
	{ width: 1280, layout: 'desktop' },
	{ width: 800, layout: 'tablet' },
	{ width: 390, layout: 'mobile' }
] as const) {
	test(`app shell at ${width}px (${layout})`, async ({ page }, info) => {
		await page.setViewportSize({ width, height: 800 });
		await signIn(page);

		// The rail (spec 23 §7.1): on desktops and tablets; phones have bottom tabs. The Library leads to the Agents page.
		const rail = page.getByTestId('rail');
		const topBar = page.getByTestId('top-bar');
		const tabs = page.getByTestId('bottom-tabs');
		if (layout === 'mobile') {
			await expect(rail).toBeHidden();
			await expect(topBar).toBeVisible();
			await expect(tabs).toBeVisible();
			// The top bar shows the otomo logo, named for assistive technology.
			await expect(topBar.getByRole('link', { name: 'otomo' })).toBeVisible();
			await expect(topBar.getByTestId('app-logo')).toBeVisible();
			// A click on it goes to the room and draws new faces.
			const faces = await topBar.getByTestId('app-logo').getAttribute('data-faces');
			await topBar.getByRole('link', { name: 'otomo' }).click();
			await expect(page).toHaveURL(/\/$/);
			await expect(topBar.getByTestId('app-logo')).not.toHaveAttribute('data-faces', faces!);
			await tabs.getByRole('link', { name: 'Library' }).click();
		} else {
			await expect(rail).toBeVisible();
			await expect(rail).toHaveAttribute('data-expanded', 'false');
			await expect(topBar).toBeHidden();
			await expect(tabs).toBeHidden();
			if (layout === 'desktop') {
				// Expanded, the rail shows the otomo logo where the name was; collapsed, a house.
				await page.getByTestId('rail-toggle').click();
				await expect(rail.locator('[data-nav="room"]').getByTestId('app-logo')).toBeVisible();
				await expect(rail.locator('[data-nav="room"]')).toHaveAccessibleName('otomo · Room');
				// A click on it goes to the room and draws new faces.
				const logo = rail.locator('[data-nav="room"]').getByTestId('app-logo');
				const faces = await logo.getAttribute('data-faces');
				await rail.locator('[data-nav="room"]').click();
				await expect(page).toHaveURL(/\/$/);
				await expect(logo).not.toHaveAttribute('data-faces', faces!);
				await page.getByTestId('rail-toggle').click();
				await expect(rail).toHaveAttribute('data-expanded', 'false');
			}
			await rail.locator('[data-nav="library"]').click();
		}
		await expect(page).toHaveURL(/\/library$/);
		await page.locator('[data-tile="agents"]').click();
		await expect(page).toHaveURL(/\/agents$/);
		await expect(page.getByRole('heading', { name: 'Agents', level: 1 })).toBeVisible();
		await expect(
			page.locator('[data-testid=connection-indicator]:visible').first()
		).toHaveAttribute('data-status', 'connected');

		await page.screenshot({
			path: info.outputPath(`shell-${width}.png`),
			fullPage: true,
			animations: 'disabled'
		});
	});
}

test('command palette navigates and deep links load the app', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 800 });
	await signIn(page);

	await page.keyboard.press('Control+k');
	await page.getByTestId('palette-input').fill('know');
	await page.keyboard.press('Enter');
	await expect(page).toHaveURL(/\/knowledge$/);

	await page.goto('/skills');
	await expect(page.getByRole('heading', { name: 'Skills', level: 1 })).toBeVisible();
});

test('appearance: dark theme and accent apply everywhere', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 800 });
	await signIn(page);
	await page.goto('/settings/appearance');

	await page.getByTestId('theme-dark').click();
	await expect(page.locator('html')).toHaveClass(/dark/);
	await page.getByTestId('accent-green').click();
	await expect(page.locator('html')).toHaveCSS('--accent-hue', '150');
	// Appearance is saved on the server (spec 20): wait for the save before reloading.
	await expect
		.poll(async () => {
			const saved = await page.request.get('/api/preferences/appearance', {
				headers: { 'X-Otomo-Client': 'web' }
			});
			return ((await saved.json()) as { value: { accent?: string } }).value.accent;
		})
		.toBe('green');

	await page.reload();
	await expect(page.locator('html')).toHaveClass(/dark/);
	await expect(page.locator('html')).toHaveCSS('--accent-hue', '150');
	await page.getByTestId('theme-light').click();
	await expect(page.locator('html')).not.toHaveClass(/dark/);
});
