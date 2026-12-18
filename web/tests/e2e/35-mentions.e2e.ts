import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 23 AF-15: mentions in the chat. A guest asks before a shell call; the user approves it inline in the host
// thread, the guest answers and the host follows up. The reply chip, the Joined list and the crew composer.

test('chat: mention a guest, approve inline, guest answer and host follow-up', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const stamp = Date.now();
	const host = await scriptedAgent(page.request, `Mention host ${stamp}`, 'echo');
	const guest = await scriptedAgent(page.request, `Mention guest ${stamp}`, 'mention-guest', {
		approvals: true,
		sandbox: true,
		builtins: ['shell']
	});
	await page.goto(`/agents/${host.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });

	// The recipient line and an ignored mention before sending.
	await composer.fill(`@${guest.slug} check the data, @nobody-${stamp} too`);
	await expect(page.getByTestId('recipients')).toHaveText(
		`To: Mention guest ${stamp} — Mention host ${stamp} won't answer`
	);
	await expect(page.getByTestId('ignored-mentions')).toContainText(`@nobody-${stamp}`);
	await composer.fill(`@${guest.slug} check the data, then @${host.slug} sum it up`);
	await expect(page.getByTestId('recipients')).toHaveText(
		`To: Mention guest ${stamp}, then Mention host ${stamp}`
	);
	await expect(page.getByTestId('ignored-mentions')).toHaveCount(0);
	await composer.press('Enter');
	await expect(page).toHaveURL(new RegExp(`/agents/${host.id}/threads/[0-9a-f-]{36}$`));
	const hostThreadId = page.url().split('/').pop()!;

	// The user's message shows the mentions as chips.
	await expect(page.getByTestId('user-message').getByTestId('mention-chip')).toHaveCount(2);

	// The guest turn card with the guest's approval inline.
	const card = page.getByTestId('guest-turn');
	await expect(card).toContainText(`Mention guest ${stamp} is working on it`);
	const approval = card.locator('[data-testid="input-card"][data-kind="Approval"]');
	await expect(approval).toHaveAttribute('data-status', 'pending');
	await expect(approval.getByTestId('approval-command')).toHaveText('$ ls data');
	await expect(card.getByTestId('guest-turn-activity')).toHaveText('Waiting for your approval');
	await page.screenshot({ path: info.outputPath('guest-turn.png') });
	await approval.getByTestId('approve').click();

	// The guest's answer replaces the card; then the host follows up.
	const message = page.getByTestId('guest-message');
	await expect(message).toHaveAttribute('data-status', 'Completed');
	await expect(message.locator('strong')).toHaveText('three');
	await expect(page.getByTestId('guest-turn')).toHaveCount(0);
	await expect(message.getByTestId('guest-turn-done')).toBeVisible();
	await expect(page.getByTestId('assistant-message').last()).toContainText('Echo:');
	await expect(page.getByTestId('chat-guests').locator(`[data-agent="${guest.id}"]`)).toBeVisible();
	await page.screenshot({ path: info.outputPath('guest-answered.png') });

	// The reply chip inserts the guest's mention; the Steer-free "Send to" applies only while the host runs.
	await page.getByTestId('reply-chip').click();
	await expect(composer).toHaveValue(`@${guest.slug} `);
	await expect(page.getByTestId('recipients')).toContainText(`To: Mention guest ${stamp}`);
	await composer.fill('');

	// Invite puts @ into the composer and opens the picker.
	await page.getByTestId('chat-invite').click();
	await expect(composer).toHaveValue('@');
	await expect(page.getByTestId('composer-menu')).toBeVisible();
	await composer.press('Escape');
	await composer.fill('');

	// The guest's thread list: "Joined" lists the host thread with the host's face.
	await page.goto(`/agents/${guest.id}/threads/new`);
	const joined = page.getByTestId('joined-threads');
	await expect(joined.locator(`[data-thread="${hostThreadId}"]`)).toBeVisible();
	await expect(page.getByTestId('thread-with').first()).toHaveText(`with Mention host ${stamp}`);
	await joined.locator(`[data-thread="${hostThreadId}"]`).click();
	await expect(page).toHaveURL(new RegExp(`/agents/${host.id}/threads/${hostThreadId}$`));

	// The guest thread's breadcrumb leads back to the host's conversation.
	await page.goto(`/agents/${guest.id}/threads/new`);
	await page.getByTestId('recent-threads').getByTestId('thread-item').first().click();
	await expect(page.getByTestId('thread-breadcrumb')).toContainText(`With`);
	await expect(page.getByTestId('thread-breadcrumb')).toContainText(`Mention host ${stamp}`);
	await expect(page.getByTestId('mention-context')).toBeVisible();
});

test('room: a crew-composer message with two mentions opens a thread with one guest', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const stamp = Date.now();
	const first = await scriptedAgent(page.request, `Crew host ${stamp}`, 'echo');
	const second = await scriptedAgent(page.request, `Crew guest ${stamp}`, 'echo');
	await page.goto('/');
	await page.getByTestId('crew-text').fill(`@${first.slug} and @${second.slug}: hello both`);
	await expect(page.getByTestId('crew-to')).toHaveAttribute('data-agent', first.id);
	await page.getByTestId('crew-send').click();
	await expect(page).toHaveURL(new RegExp(`/agents/${first.id}/threads/[0-9a-f-]{36}$`));
	const guests = page.getByTestId('chat-guests');
	await expect(guests.locator('li')).toHaveCount(1);
	await expect(guests.locator(`[data-agent="${second.id}"]`)).toBeVisible();
	await expect(page.getByTestId('guest-message')).toHaveAttribute('data-status', 'Completed');
	await expect(page.getByTestId('assistant-message').last()).toContainText('Echo:');
});
