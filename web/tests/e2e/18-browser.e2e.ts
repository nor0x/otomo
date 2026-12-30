import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 10 BR-06 against the fake sandbox engine, whose browser streams a fake screen (two small JPEG frames in
// turn): browser tool cards with the page URL and a screenshot thumbnail, the live view beside the chat and on the
// computer page with the driver lease, the URL bar for the driver, the browser mode setting with its warning, and
// the screenshot of a headless browser, resetting the profile, and saving screenshots into the sandbox (BR-08).

test('browser: tool cards, live view with take control and give back, settings, headless screenshot', async ({
	page
}, info) => {
	// One long walk through the browser features; the default 30 s is too tight for it on a slow machine.
	test.setTimeout(90_000);
	await page.setViewportSize({ width: 1400, height: 950 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Surfer', 'browser', { browser: 'Headful' });

	// The agent browses: its tool cards show the page and the screenshot.
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Look at example.com');
	await composer.press('Enter');
	await expect(page.getByText('The page is open.')).toBeVisible();
	const navigate = page.locator('[data-testid="tool-call"][data-tool="browser_navigate"]');
	await expect(navigate).toHaveAttribute('data-status', 'Succeeded');
	await expect(navigate).toContainText('https://example.com/');
	const screenshot = page.locator('[data-testid="tool-call"][data-tool="browser_screenshot"]');
	// Collapsed, a card shows no image; expanded, the result has it.
	await expect(screenshot).toHaveAttribute('data-status', 'Succeeded');
	await expect(screenshot.getByRole('img')).toHaveCount(0);
	await screenshot.getByRole('button').click();
	const thumbnail = screenshot.getByTestId('tool-images').getByRole('img');
	await expect(thumbnail).toHaveAttribute('alt', 'Screenshot of https://example.com/');
	await expect
		.poll(() => thumbnail.evaluate((img: HTMLImageElement) => img.naturalWidth))
		.toBeGreaterThan(0);

	// The live view beside the chat: frames arrive; nobody drives, so the URL bar is read-only.
	await page.getByRole('button', { name: 'Open the browser live view' }).click();
	const view = page.getByTestId('sandbox-side-panel').getByTestId('browser-view');
	await expect(view).toHaveAttribute('data-mode', 'Headful');
	const screen = view.getByTestId('browser-screen');
	await expect(screen).toHaveAttribute('data-status', 'connected');
	await expect(screen).toHaveAttribute('data-frame', 'shown');
	await expect(view.getByTestId('browser-lease')).toHaveText('Nobody is driving');
	const address = view.getByLabel('Address');
	await expect(address).toHaveValue('https://example.com/');
	await expect(address).toHaveAttribute('readonly', '');
	await page.screenshot({ path: info.outputPath('live-view-panel.png') });

	// Screenshot (BR-08): saved into the sandbox without driving; "Add to message" puts its path into the message box.
	await view.getByRole('button', { name: 'Save a screenshot to the sandbox' }).click();
	const saved = page.getByTestId('screenshot-toast');
	await expect(saved).toContainText(/Saved to screenshots\/screenshot-\d{8}-\d{6}\.png/);
	const savedName = (await saved.getByTestId('screenshot-toast-path').innerText()).match(
		/screenshot-[\d-]+\.png/
	)![0];
	await saved.getByRole('button', { name: 'Add to message' }).click();
	await expect(saved).toBeHidden();
	await expect(composer).toHaveValue(`\`/home/agent/workspace/screenshots/${savedName}\``);
	await composer.fill('');

	// Take control: the lease shows it, the URL bar navigates, input reaches the screen.
	await view.getByRole('button', { name: 'Take control' }).click();
	await expect(view.getByTestId('browser-lease')).toHaveText('You are driving');
	await expect(view).toHaveAttribute('data-driving', 'true');
	await expect(address).not.toHaveAttribute('readonly');
	await address.fill('example.org/docs');
	await address.press('Enter');
	await expect(address).toHaveValue('https://example.org/docs');
	await expect(view.getByRole('button', { pressed: true })).toHaveAttribute(
		'title',
		'https://example.org/docs'
	);
	await screen.locator('canvas').click({ position: { x: 40, y: 40 } });
	await page.keyboard.type('hi');
	await page.keyboard.press('Enter');
	await view.getByRole('button', { name: 'New tab' }).click();
	await expect(view.getByTestId('tab-strip-item')).toHaveCount(2);

	// The computer page shows the same lease.
	await page.goto(`/agents/${agent.id}/computer/browser`);
	const full = page.getByTestId('browser-view');
	await expect(full.getByTestId('browser-lease')).toHaveText('You are driving');
	await expect(full.getByTestId('browser-screen')).toHaveAttribute('data-frame', 'shown');
	await full.getByRole('button', { name: 'Open full screen' }).click();
	await expect(full).toHaveClass(/fixed/);
	await page.screenshot({ path: info.outputPath('live-view-full-screen.png') });
	await full.getByRole('button', { name: 'Leave full screen' }).click();

	// Screenshot of the whole page from the menu, then "Open in Files": the file is listed and selected.
	await full.getByRole('button', { name: 'Screenshot options' }).click();
	await page.getByRole('menuitem', { name: 'Full page' }).click();
	const fullPage = page.getByTestId('screenshot-toast');
	await expect(fullPage).toBeVisible();
	const fullPageName = (await fullPage.getByTestId('screenshot-toast-path').innerText()).match(
		/screenshot-[\d-]+\.png/
	)![0];
	await fullPage.getByRole('button', { name: 'Open in Files' }).click();
	await expect(page).toHaveURL(/\/computer\/files\?path=/);
	const files = page.getByTestId('file-browser');
	await expect(files.getByTestId('file-path')).toHaveText('/home/agent/workspace/screenshots');
	await expect(files.getByRole('button', { name: savedName, exact: true })).toBeVisible();
	await expect(files.getByRole('button', { name: fullPageName, exact: true })).toBeVisible();
	await expect(files.getByTestId('file-preview')).toContainText(fullPageName);
	await expect
		.poll(() =>
			files
				.getByTestId('file-preview')
				.getByRole('img')
				.evaluate((img: HTMLImageElement) => img.naturalWidth)
		)
		.toBeGreaterThan(0);
	await page.goto(`/agents/${agent.id}/computer/browser`);
	await full.getByRole('button', { name: 'Give control back' }).click();
	await expect(full.getByTestId('browser-lease')).toHaveText('Nobody is driving');
	await expect(full.getByLabel('Address')).toHaveAttribute('readonly', '');

	// Settings: headless, with the warning when the agent can also control the workspace.
	await page.goto(`/agents/${agent.id}/settings/sandbox`);
	const modes = page.getByTestId('browser-mode');
	await expect(modes.getByRole('radio', { name: /With live view/ })).toBeChecked();
	await modes.getByRole('radio', { name: /Headless/ }).check();
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();

	await page.goto(`/agents/${agent.id}/computer/browser`);
	const headless = page.getByTestId('browser-view');
	await expect(headless).toHaveAttribute('data-mode', 'Headless');
	await expect(headless.getByTestId('browser-screen')).toHaveCount(0);
	await headless.getByRole('button', { name: 'Show last screenshot' }).click();
	const shot = headless.getByTestId('browser-screenshot');
	await expect(shot).toBeVisible();
	await expect
		.poll(() => shot.evaluate((img: HTMLImageElement) => img.naturalWidth))
		.toBeGreaterThan(0);

	// Reset browser profile (BR-07): after a confirmation the browser stops.
	await page.goto(`/agents/${agent.id}/settings/sandbox`);
	await page.getByRole('button', { name: 'Reset browser profile' }).click();
	const dialog = page.getByRole('dialog', { name: 'Reset the browser profile?' });
	await expect(dialog).toContainText('every login, cookie and saved site setting');
	await dialog.getByRole('button', { name: 'Reset profile' }).click();
	await expect(page.getByText('Browser profile reset.')).toBeVisible();
	await page.goto(`/agents/${agent.id}/computer/browser`);
	await expect(
		page.getByTestId('browser-view').getByText('The browser is not running.')
	).toBeVisible();

	// An agent that can control the workspace: turning its browser on warns about logins (spec 10 §8).
	const admin = await scriptedAgent(page.request, 'Admin surfer', 'browser', {
		sandbox: true,
		workspaceControl: true
	});
	await page.goto(`/agents/${admin.id}/settings/sandbox`);
	const adminModes = page.getByTestId('browser-mode');
	await expect(adminModes.getByRole('radio', { name: /^Off/ })).toBeChecked();
	await expect(page.getByTestId('browser-warnings')).toBeEmpty();
	await adminModes.getByRole('radio', { name: /With live view/ }).check();
	await expect(page.getByTestId('browser-warnings')).toContainText(
		'The browser profile can keep your logins for sites, and this agent can also control the workspace.'
	);
});
