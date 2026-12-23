import { expect, test, type Locator, type Page } from './fixtures.ts';
import { fakeConnection, scriptedAgent, signIn } from './helpers.ts';

// Spec 19 §6.3, phones: the empty composer is one row (Stop in place of Send during a run); focus, text or attachments
// open it to a full-width textarea with the buttons below. The script tests/e2e/scripts/slow.json streams for ~16 s.

test.use({ viewport: { width: 360, height: 740 }, hasTouch: true, isMobile: true });

/** Turns voice input on (with the Fake provider) or off, so the row holds every button it can. */
async function voiceInput(page: Page, on: boolean): Promise<void> {
	await page.goto('/settings/speech');
	const settings = page.getByTestId('speech-settings');
	if (on) {
		await settings.getByRole('radio', { name: 'With a provider' }).click();
		await settings.getByTestId('speech-connection').selectOption({ label: 'Scripted' });
		await settings.getByTestId('speech-hosted-model').fill('whisper');
	} else await settings.getByRole('radio', { name: 'Off' }).click();
	await settings.getByTestId('speech-save').click();
	await expect(settings.getByTestId('speech-status')).toHaveText(
		on ? 'Voice input is ready' : 'Voice input is off'
	);
}

async function box(locator: Locator) {
	const found = await locator.boundingBox();
	expect(found).not.toBeNull();
	return found!;
}

/** Every visible button of the composer is at least 44 × 44 px and inside the screen. */
async function expectTapTargets(page: Page, names: string[]): Promise<void> {
	const width = page.viewportSize()!.width;
	for (const name of names) {
		const {
			x,
			width: w,
			height: h
		} = await box(page.getByTestId('composer').getByRole('button', { name, exact: true }));
		expect(Math.round(w), `${name} width`).toBeGreaterThanOrEqual(44);
		expect(Math.round(h), `${name} height`).toBeGreaterThanOrEqual(44);
		expect(x, `${name} left`).toBeGreaterThanOrEqual(0);
		expect(x + w, `${name} right`).toBeLessThanOrEqual(width);
	}
}

/** The placeholder fits on one line of the textarea. */
async function expectPlaceholderFits(textarea: Locator): Promise<void> {
	const fits = await textarea.evaluate((el: HTMLTextAreaElement) => {
		const style = getComputedStyle(el);
		const context = document.createElement('canvas').getContext('2d')!;
		context.font = style.font;
		const inner = el.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
		return { text: context.measureText(el.placeholder).width, inner };
	});
	expect(fits.text).toBeLessThanOrEqual(fits.inner);
}

test('phone composer: one row at rest, opens on tap, stop and steer during a run', async ({
	page
}, info) => {
	await signIn(page, '/agents');
	await fakeConnection(page.request);
	const agent = await scriptedAgent(page.request, 'Pocket worker', 'slow');
	await voiceInput(page, true);
	try {
		await page.goto(`/agents/${agent.id}/threads/new`);
		const form = page.getByTestId('composer');
		const composer = page.getByLabel('Message', { exact: true });
		const mic = form.getByTestId('dictation-button');
		const stop = form.getByRole('button', { name: 'Stop', exact: true });
		const send = form.getByRole('button', { name: 'Send', exact: true });

		// Idle: one row, and opening the chat does not open the box.
		await expect(mic).toBeVisible();
		await expect(form).toHaveAttribute('data-compact', 'true');
		await expect(composer).not.toBeFocused();
		await expectTapTargets(page, ['Attach files', 'Start voice input', 'Send']);
		await expectPlaceholderFits(composer);
		const closed = await box(form);
		await page.screenshot({ path: info.outputPath('phone-idle.png') });

		// A tap opens it: the text on its own full-width row, the buttons below.
		await composer.tap();
		await expect(form).toHaveAttribute('data-compact', 'false');
		await expect(composer).toBeFocused();
		const text = await box(composer);
		const attach = await box(form.getByRole('button', { name: 'Attach files' }));
		expect(text.width).toBeGreaterThan(300);
		expect(attach.y).toBeGreaterThanOrEqual(text.y + text.height);

		// The slash menu opens above the box and stays on the screen.
		await composer.pressSequentially('/tr');
		const menu = await box(page.getByTestId('composer-menu'));
		expect(menu.y).toBeGreaterThanOrEqual(0);
		expect(menu.y + menu.height).toBeLessThanOrEqual((await box(composer)).y);
		await composer.fill('');

		// Leaving it empty closes it again; leaving it with text does not.
		await page.getByTestId('agent-greeting').first().tap();
		await expect(form).toHaveAttribute('data-compact', 'true');
		expect((await box(form)).height).toBe(closed.height);
		await composer.fill('Start working');
		await composer.blur();
		await page.waitForTimeout(400);
		await expect(form).toHaveAttribute('data-compact', 'false');
		await page.screenshot({ path: info.outputPath('phone-typing.png') });

		// Sending closes it, and Stop takes the place of Send.
		await send.tap();
		await expect(page.getByTestId('assistant-message').first()).toContainText('Working on step 1.');
		await expect(form).toHaveAttribute('data-compact', 'true');
		await expect(composer).not.toBeFocused();
		await expect(stop).toBeVisible();
		await expect(page.getByTestId('composer-submit')).toBeHidden();
		expect((await box(form)).height).toBe(closed.height);
		await expectTapTargets(page, ['Attach files', 'Start voice input', 'Stop']);
		await expectPlaceholderFits(composer);
		await page.screenshot({ path: info.outputPath('phone-running.png') });

		// Typing during the run: stop, steer and the queue choice are all there.
		await composer.tap();
		await composer.fill('Focus on step 3 and compare it with the results from yesterday');
		await expectTapTargets(page, [
			'Attach files',
			'Start voice input',
			'Stop',
			'Steer',
			'More send options'
		]);
		await page.screenshot({ path: info.outputPath('phone-running-typing.png') });
		await form.getByRole('button', { name: 'More send options' }).tap();
		await page.getByRole('menuitem', { name: 'Queue instead' }).tap();
		await expect(
			page.getByTestId('user-message').filter({ hasText: 'Focus on step 3' })
		).toBeVisible();
		await expect(form).toHaveAttribute('data-compact', 'true');

		// Stop works from the one-row box (the queued run starts next; stop it too).
		await expect(async () => {
			if (await stop.isVisible()) await stop.tap();
			await expect(page.getByTestId('run-status')).toBeHidden({ timeout: 1_000 });
		}).toPass({ timeout: 20_000 });
		await expect(send).toBeVisible();
	} finally {
		await voiceInput(page, false);
	}
});

test('phone composer: a kept draft opens the box, but not the keyboard', async ({ page }) => {
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Pocket drafts', 'echo');
	await page.goto(`/agents/${agent.id}/threads/new`);
	const form = page.getByTestId('composer');
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Half a thought');
	await page.goto('/agents');
	await page.goto(`/agents/${agent.id}/threads/new`);
	await expect(composer).toHaveValue('Half a thought');
	await expect(form).toHaveAttribute('data-compact', 'false');
	await expect(composer).not.toBeFocused();
});
