import { expect, test } from './fixtures.ts';
import { changeLayout, resetLayout, scriptedAgent, signIn } from './helpers.ts';

// Spec 27 OU-08 (script tests/e2e/scripts/openui-artifacts.json): a UI of a message is saved as an artifact and opens in
// the side panel, where its `@ToAssistant` sends to the artifact's thread. In the home `artifact` widget the same
// button only prefills that thread's composer (§6.3).

test('openui: save a UI as an artifact, open it, and use it in a widget', async ({ page }) => {
	await page.setViewportSize({ width: 1400, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Scripted plans', 'openui-artifacts');
	const submissions: unknown[] = [];
	page.on('request', (request) => {
		if (request.method() === 'POST' && request.url().endsWith('/submissions'))
			submissions.push(request.postDataJSON());
	});

	await page.goto(`/agents/${agent.id}`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Compare the plans');
	await composer.press('Enter');
	const answer = page.getByTestId('assistant-message').first();
	await expect(answer).toHaveAttribute('data-state', 'Sealed');
	await expect(answer.getByTestId('openui-block')).toContainText('Plans');
	await page.waitForURL(/\/threads\/[0-9a-f-]{36}$/);
	const threadUrl = new URL(page.url()).pathname;

	// "Save as artifact" in the block's menu: a new artifact, opened in the panel, and a card with a preview in the chat.
	const saved = page.waitForResponse(
		(r) => r.request().method() === 'POST' && /\/ui-blocks\/0\/artifact$/.test(r.url())
	);
	await answer.getByRole('button', { name: 'UI options' }).click();
	await page.getByRole('menuitem', { name: 'Save as artifact' }).click();
	const response = await saved;
	expect(response.status()).toBe(201);
	const artifactId = ((await response.json()) as { id: string }).id;

	const panel = page.getByTestId('artifact-panel');
	const view = panel.getByTestId('artifact-openui');
	await expect(view).toContainText('Plans');
	const card = page.locator('[data-testid="artifact-card"][data-kind="OpenUi"]');
	await expect(card.getByTestId('artifact-card-preview')).toContainText('Plans');

	// In the panel, the button sends to the artifact's thread, marked as coming from the artifact.
	await view.getByRole('button', { name: 'Pick Pro' }).click();
	await expect(page.getByTestId('ui-action-message')).toHaveCount(1);
	await expect(page.getByTestId('assistant-message').nth(1)).toContainText('Pro it is.');
	expect(submissions.at(-1)).toEqual(
		expect.objectContaining({
			text: 'Pick Pro',
			uiAction: expect.objectContaining({
				source: { kind: 'Artifact', artifactId, versionNumber: 1 }
			})
		})
	);

	// In a home widget, the button only fills in the thread's composer.
	await changeLayout(page.request, (layout) => ({
		...layout,
		home: {
			widgets: [{ id: 'plans', type: 'artifact', size: 'lg', options: { artifactId } }]
		}
	}));
	const sent = submissions.length;
	await page.goto('/');
	const widget = page.locator(`[data-testid="artifact-widget"][data-artifact="${artifactId}"]`);
	await expect(widget.getByTestId('artifact-openui')).toContainText('Plans');
	await widget.getByRole('button', { name: 'Pick Pro' }).click();
	await page.waitForURL((url) => url.pathname === threadUrl);
	await expect(page.getByLabel('Message', { exact: true })).toHaveValue('Pick Pro');
	await page.waitForTimeout(400);
	expect(submissions.length).toBe(sent);
	await expect(page.getByTestId('ui-action-message')).toHaveCount(1);

	await resetLayout(page.request);
});
