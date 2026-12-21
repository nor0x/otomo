import { expect, test } from './fixtures.ts';
import { fakeConnection, scriptedAgent, signIn } from './helpers.ts';

// Spec 29 SP-08: voice input end to end. Chromium's fake microphone (a beep) records, the server transcribes with
// the Fake provider (always "This is a fake transcript."), and the transcript lands in the message box unsent.

test.use({
	launchOptions: {
		args: ['--use-fake-ui-for-media-stream', '--use-fake-device-for-media-stream']
	},
	permissions: ['microphone']
});

const transcript = 'This is a fake transcript.';

test('voice input: settings, try it, dictate into the composer, discard with Esc, turn off', async ({
	page
}) => {
	await signIn(page, '/settings/speech');
	await fakeConnection(page.request);
	await page.reload();

	const settings = page.getByTestId('speech-settings');
	await expect(settings.getByTestId('speech-status')).toHaveText('Voice input is off');

	// With a provider: the Fake connection and any model ID.
	await settings.getByRole('radio', { name: 'With a provider' }).click();
	await expect(settings.getByText(/Audio is sent to the provider\./)).toBeVisible();
	await settings.getByTestId('speech-connection').selectOption({ label: 'Scripted' });
	await settings.getByTestId('speech-hosted-model').fill('whisper');
	await settings.getByTestId('speech-save').click();
	await expect(settings.getByTestId('speech-status')).toHaveText('Voice input is ready');

	// Try it transcribes into its own box.
	const tryIt = page.getByTestId('speech-try');
	const tryButton = tryIt.getByTestId('dictation-button');
	await tryButton.click();
	await expect(tryButton).toHaveAttribute('data-state', 'recording');
	await expect(tryButton).toHaveAttribute('aria-pressed', 'true');
	await page.waitForTimeout(800);
	await tryButton.click();
	await expect(tryIt.getByTestId('speech-try-result')).toHaveValue(transcript);

	// In a chat, the transcript goes to the caret and waits to be sent.
	const agent = await scriptedAgent(page.request, 'Listener', 'slow');
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	const mic = page.getByTestId('composer').getByTestId('dictation-button');
	const send = page.getByRole('button', { name: 'Send' });
	await composer.fill('Note:');
	await mic.click();
	await expect(mic).toHaveAttribute('data-state', 'recording');
	await expect(page.getByTestId('dictation-clock')).toBeVisible();
	await expect(send).toBeDisabled();
	await page.waitForTimeout(800);
	await mic.click();
	await expect(composer).toHaveValue(`Note: ${transcript}`);
	await expect(composer).toBeFocused();
	await expect(send).toBeEnabled();
	await expect(page.getByTestId('user-message')).toHaveCount(0);

	// Esc while recording discards: nothing is transcribed.
	await composer.fill('Kept');
	await mic.click();
	await expect(mic).toHaveAttribute('data-state', 'recording');
	await page.keyboard.press('Escape');
	await expect(mic).toHaveAttribute('data-state', 'idle');
	await page.waitForTimeout(500);
	await expect(composer).toHaveValue('Kept');

	// Off hides the button.
	await page.goto('/settings/speech');
	await settings.getByRole('radio', { name: 'Off' }).click();
	await settings.getByTestId('speech-save').click();
	await expect(settings.getByTestId('speech-status')).toHaveText('Voice input is off');
	await page.goto(`/agents/${agent.id}/threads/new`);
	await expect(page.getByLabel('Message', { exact: true })).toBeVisible();
	await expect(page.getByTestId('dictation-button')).toHaveCount(0);
});
