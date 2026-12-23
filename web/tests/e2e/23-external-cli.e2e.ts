import { expect, test, type Page } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 08 EH-10: an external CLI agent against the fake sandbox, where scripts/e2e-server.sh emulates Claude Code
// (src/Otomo.Sandbox/Fake/FakeCliEmulator.cs, transcript tests/fixtures/fake-cli/e2e/claude.jsonl). No vendor CLI or
// account is used. Harness section, the terms notice, status with Install and Sign in, a chat run, the error action
// link and "Open in terminal".

async function noHorizontalOverflow(page: Page) {
	const overflow = await page.evaluate(
		() => document.documentElement.scrollWidth - document.documentElement.clientWidth
	);
	expect(overflow).toBeLessThanOrEqual(0);
}

test('external CLI agent: harness, terms, install, sign-in, a run and the terminal', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const agent = await scriptedAgent(page.request, 'Claude coder', 'slow', { sandbox: true });

	// Agent editor → Harness: switch to an external CLI agent.
	await page.goto(`/agents/${agent.id}/settings/harness`);
	const section = page.getByTestId('section-harness');
	await section.getByTestId('harness-ExternalCli').check();
	await expect(section.getByTestId('harness-cli-ClaudeCode')).toBeChecked();
	await expect(section.getByTestId('harness-auth-Account')).toBeChecked();
	await expect(section.getByTestId('harness-permission-AskOtomo')).toBeChecked();

	// The warnings: an API key bills the vendor's API; "Allow everything" leaves the sandbox as the only boundary.
	await section.getByTestId('harness-auth-ApiKey').check();
	await expect(section.getByTestId('harness-secret')).toBeVisible();
	await section.getByTestId('harness-permission-BypassAll').check();
	await expect(section.getByTestId('harness-permission-warnings')).not.toBeEmpty();
	await page.screenshot({ path: info.outputPath('harness-warnings.png'), fullPage: true });
	await section.getByTestId('harness-auth-Subscription').check();
	await expect(section.getByTestId('harness-secret')).toHaveCount(0);
	await section.getByTestId('harness-permission-AskOtomo').check();
	await expect(page.getByTestId('cli-terms')).toHaveAttribute('data-acknowledged', 'false');

	const saveBar = page.getByTestId('save-bar');
	await saveBar.getByRole('button', { name: 'Save' }).click();
	await expect(saveBar).toHaveCount(0);

	// A message before the terms are acknowledged: the run fails with a link to the harness settings.
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('What is in the workspace?');
	await composer.press('Enter');
	const action = page.getByTestId('error-action');
	await expect(action).toHaveText('Review the terms');
	await action.click();
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/settings/harness$`));

	// Terms of service: acknowledged once, then shown with its date.
	const terms = page.getByTestId('cli-terms');
	await expect(terms).toContainText('You are responsible for checking that your use complies.');
	await terms.getByTestId('cli-terms-acknowledge').click();
	await expect(terms).toHaveAttribute('data-acknowledged', 'true');
	await expect(terms.getByTestId('cli-terms-acknowledge')).toHaveCount(0);

	// Status: not installed → Install (output shown) → installed, not signed in → Sign in in a sandbox terminal.
	const status = page.getByTestId('cli-status');
	await status.getByTestId('cli-check').click();
	await expect(status.getByTestId('cli-state')).toHaveAttribute('data-state', 'notInstalled');
	await status.getByTestId('cli-install').click();
	await expect(status.getByTestId('cli-install-output')).toContainText('@anthropic-ai/claude-code');
	await expect(status.getByTestId('cli-state')).toHaveAttribute('data-state', 'notSignedIn');
	await expect(status).toContainText('Installed (version 2.1.346)');
	await status.getByTestId('cli-sign-in').click();
	const terminal = page.getByTestId('cli-terminal');
	await expect(terminal).toContainText('$ claude auth login');
	await expect(terminal.getByTestId('cli-terminal-notice')).toBeVisible();
	await page.screenshot({ path: info.outputPath('sign-in-terminal.png') });
	await terminal.getByRole('button', { name: 'Close' }).click();
	await expect(status.getByTestId('cli-state')).toHaveAttribute('data-state', 'ready');
	await expect(status).toContainText('Signed in');
	await page.screenshot({ path: info.outputPath('harness-ready.png'), fullPage: true });

	// A run: the transcript's thinking, a tool call, the answer, and an unknown event shown as text (not HTML).
	await page.goto(`/agents/${agent.id}/threads/new`);
	await composer.fill('What is in the workspace?');
	await composer.press('Enter');
	await expect(page.getByTestId('assistant-message').last()).toContainText(
		'(fake Claude Code, no model was called)'
	);
	const tool = page.locator('[data-testid="tool-call"][data-tool="cli.Bash"]');
	await expect(tool).toHaveAttribute('data-status', 'Succeeded');
	// An image in a tool result (issue 33): nothing while the card is collapsed, the image itself when it is open.
	const shot = page.locator(
		'[data-testid="tool-call"][data-tool="cli.mcp__otomo__browser_screenshot"]'
	);
	await expect(shot).toHaveAttribute('data-status', 'Succeeded');
	await expect(shot.getByRole('img')).toHaveCount(0);
	await shot.getByRole('button').click();
	await expect(shot.getByTestId('tool-result')).toHaveText(
		'Screenshot of https://example.com/ saved as screenshot-1.png.'
	);
	const image = shot.getByTestId('tool-images').getByRole('img');
	await expect
		.poll(() => image.evaluate((img: HTMLImageElement) => img.naturalWidth))
		.toBeGreaterThan(0);
	await expect(shot.getByTestId('tool-images').getByRole('link')).toHaveAttribute(
		'href',
		/\/api\/files\/[0-9a-f-]+$/
	);
	const event = page.getByTestId('external-event').last();
	await expect(event).toContainText('CLI event: mystery_event');
	await event.locator('summary').click();
	await expect(event.locator('pre')).toContainText('<img src=x onerror=alert(1)>');
	await expect(page.locator('img[src="x"]')).toHaveCount(0);
	await expect(page.locator('b', { hasText: 'not html' })).toHaveCount(0);

	await expect(page.getByTestId('model-badge')).toHaveText('claude-code:default');

	// Open in terminal: the thread's CLI session, resumed in the workspace, with the "not mirrored" notice.
	await page.getByTestId('cli-terminal-open').click();
	await expect(terminal).toContainText(
		'$ cd /home/agent/workspace && claude --resume e2e-claude-session'
	);
	await expect(terminal.getByTestId('cli-terminal-notice')).toContainText(
		'not mirrored into this thread'
	);
	await page.screenshot({ path: info.outputPath('thread-terminal.png') });
	await terminal.getByRole('button', { name: 'Close' }).click();
	await expect(terminal).toHaveCount(0);

	// Phones: the harness section and the thread fit 390 px.
	await page.setViewportSize({ width: 390, height: 844 });
	await noHorizontalOverflow(page);
	await page.screenshot({ path: info.outputPath('thread-390.png'), fullPage: true });
	await page.goto(`/agents/${agent.id}/settings/harness`);
	await expect(page.getByTestId('cli-status')).toBeVisible();
	await noHorizontalOverflow(page);
	await page.screenshot({ path: info.outputPath('harness-390.png'), fullPage: true });
});

test('the Model section says that an external CLI agent uses the harness model', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const agent = await scriptedAgent(page.request, 'Model notice', 'slow', { sandbox: true });
	const nav = page.getByRole('navigation', { name: 'Agent settings sections' });
	const notice = page.getByTestId('model-harness-notice');
	const nativeOnly = page.getByTestId('model-native-only');

	// A native agent: no notice, and its fallbacks are in view.
	await page.goto(`/agents/${agent.id}/settings/model`);
	await expect(page.getByText('Fallback models')).toBeVisible();
	await expect(notice).toHaveCount(0);
	await expect(nativeOnly).toHaveCount(0);

	// The notice follows the draft: it is there before the new harness is saved, with the CLI's default model.
	await nav.getByRole('link', { name: 'Harness' }).click();
	await page.getByTestId('harness-ExternalCli').check();
	await nav.getByRole('link', { name: 'Model', exact: true }).click();
	await expect(notice).toContainText('This agent runs on Claude Code');
	await expect(notice).toContainText("the CLI's default");
	await expect(page.getByText('Side-task model', { exact: true })).toBeVisible();
	await expect(page.getByText('Fallback models')).toBeHidden();
	await nativeOnly.locator('summary').click();
	await expect(page.getByText('Fallback models')).toBeVisible();
	await page.screenshot({ path: info.outputPath('model-notice.png'), fullPage: true });

	// The link opens the Harness section and keeps the draft; the notice shows the model and CLI chosen there.
	await notice.getByRole('link', { name: 'Open harness settings' }).click();
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/settings/harness$`));
	await page.getByTestId('harness-cli-Codex').check();
	await page.getByLabel('CLI model').fill('gpt-5-codex');
	await nav.getByRole('link', { name: 'Model', exact: true }).click();
	await expect(notice).toContainText('This agent runs on Codex CLI');
	await expect(notice).toContainText('gpt-5-codex');

	// Phones: the notice fits 390 px.
	await page.setViewportSize({ width: 390, height: 844 });
	await noHorizontalOverflow(page);
	await page.screenshot({ path: info.outputPath('model-notice-390.png'), fullPage: true });

	// Back to otomo's own loop: the notice is gone, still without saving.
	await nav.getByRole('link', { name: 'Harness' }).click();
	await page.getByTestId('harness-Native').check();
	await nav.getByRole('link', { name: 'Model', exact: true }).click();
	await expect(page.getByText('Fallback models')).toBeVisible();
	await expect(notice).toHaveCount(0);
});
