import { expect, test } from './fixtures.ts';
import { mockProviderPort } from '../../playwright.config.ts';
import { changeLayout, scriptedAgent, signIn } from './helpers.ts';

// Spec 15 HL-09: the inbox with its nav badge, the notification center and Settings → Notifications.

test('inbox: answer a question, open its notification, configure notifications', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/inbox');
	// Earlier files leave their own notifications unread; start from none so the bell's dot means this file's.
	await page.request.post('/api/notifications/read-all', { headers: { 'X-Otomo-Client': 'e2e' } });
	// The badge with its count shows in the expanded rail.
	await changeLayout(page.request, (layout) => ({
		...layout,
		rail: { ...layout.rail, expanded: true }
	}));
	await page.reload();
	const inbox = page.getByTestId('inbox');
	await expect(inbox.getByText('Nothing waiting for you')).toBeVisible();
	await page.screenshot({ path: info.outputPath('inbox-empty.png') });

	// The agent asks a question; the nav badge counts it.
	const agent = await scriptedAgent(page.request, 'Inbox helper', 'inbox');
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Deploy it.');
	await composer.press('Enter');
	await expect(page.locator('[data-testid="input-card"][data-status="pending"]')).toBeVisible();
	const badge = page.getByTestId('rail').getByTestId('inbox-badge');
	await expect(badge).toHaveText('1');
	// The agent's avatar in the rail counts its request too (spec 23 §7.1).
	const railAgent = page.locator(`[data-testid="rail-agent"][data-agent="${agent.id}"]`);
	await expect(railAgent.getByTestId('rail-badge')).toHaveText('1');

	// Answer it from the inbox: one click on a single-choice option.
	await page.getByTestId('rail').locator('[data-nav="inbox"]').click();
	const item = inbox.getByTestId('inbox-item');
	await expect(item).toHaveCount(1);
	await expect(item).toContainText('Inbox helper');
	await expect(item.getByTestId('input-card')).toContainText('Where should I deploy?');
	await page.screenshot({ path: info.outputPath('inbox.png') });
	await item.getByTestId('option-staging').click();
	// The resolved event refreshes the list: the answered request leaves the pending view.
	await expect(inbox.getByText('Nothing waiting for you')).toBeVisible();
	await expect(badge).toBeHidden();
	await expect(railAgent.getByTestId('rail-badge')).toHaveCount(0);

	// The notification center lists the request; clicking opens the thread.
	const bell = page.getByTestId('rail').getByTestId('notification-bell');
	await expect(bell.getByTestId('notification-dot')).toBeVisible();
	await bell.click();
	const center = page.getByTestId('notification-center');
	const notification = center.getByTestId('notification').first();
	await expect(notification).toContainText('Inbox helper asks a question');
	await expect(notification).toHaveAttribute('data-read', 'false');
	await page.screenshot({ path: info.outputPath('notification-center.png') });
	await notification.click();
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/[0-9a-f-]{36}$`));
	await expect(page.getByText('Deploying to staging.')).toBeVisible();
	await expect(page.getByTestId('input-summary')).toHaveText('Staging');
	await expect(bell.getByTestId('notification-dot')).toBeHidden();

	// The answered request is in the inbox history.
	await page.goto('/inbox');
	await expect(inbox.getByText('Nothing waiting for you')).toBeVisible();
	await page.getByLabel('Show answered').check();
	await expect(
		inbox.getByTestId('inbox-item').filter({ hasText: 'Inbox helper' }).getByTestId('input-summary')
	).toHaveText('Staging');

	// Settings → Notifications: an event toggle and an ntfy channel whose token is never shown again.
	await page.goto('/settings/notifications');
	const settings = page.getByTestId('notification-settings');
	await expect(settings.getByRole('heading', { name: 'Push notifications' })).toBeVisible();
	await settings.getByLabel('A long or scheduled run finishes').uncheck();
	await settings.getByRole('button', { name: 'Add channel' }).click();
	const channel = settings.getByTestId('channel');
	await channel.getByLabel('Name').fill('Phone');
	await channel.getByLabel('Topic URL').fill(`http://127.0.0.1:${mockProviderPort}/ntfy/otomo`);
	await channel.getByLabel('Access token (optional)').fill('tk_e2e_secret');
	await settings.getByRole('button', { name: 'Save notification settings' }).click();
	await expect(page.getByText('Notification settings saved.')).toBeVisible();
	await expect(channel.getByLabel('Access token (optional)')).toHaveValue('');
	await expect(channel.getByLabel('Access token (optional)')).toHaveAttribute(
		'placeholder',
		/Stored/
	);
	await page.reload();
	await expect(settings.getByLabel('A long or scheduled run finishes')).not.toBeChecked();
	await expect(channel.getByLabel('Name')).toHaveValue('Phone');
	expect(await page.content()).not.toContain('tk_e2e_secret');
	await settings.getByRole('button', { name: 'Send a test notification' }).click();
	await expect(settings.getByTestId('test-results')).toContainText('Phone');
	await page.screenshot({ path: info.outputPath('notification-settings.png'), fullPage: true });
});
