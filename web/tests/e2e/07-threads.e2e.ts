import { readFile } from 'node:fs/promises';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 19 UI-11: thread list (new, search, pinned, archived), header actions (rename, pin, archive, delete)
// and export as markdown. Uses the Fake provider's built-in `echo` model.

test('threads: list, rename, pin, search, export, archive and delete', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Echo bot', 'echo');
	await page.goto(`/agents/${agent.id}`);
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/new$`));

	const list = page.getByTestId('thread-list');
	const composer = page.getByLabel('Message', { exact: true });
	await expect(list.getByText('No chats yet.')).toBeVisible();
	await expect(page.getByTestId('model-badge')).toHaveText('echo');

	// First chat.
	await composer.fill('First topic');
	await composer.press('Enter');
	await expect(page.getByTestId('assistant-message')).toContainText('Echo: First topic');
	const firstUrl = page.url();
	const firstId = firstUrl.split('/').pop()!;
	await expect(list.getByTestId('thread-item')).toHaveCount(1);

	// Rename inline.
	await page.getByTestId('thread-title').click();
	const titleInput = page.getByLabel('Chat title');
	await titleInput.fill('Renamed chat');
	await titleInput.press('Enter');
	await expect(page.getByTestId('thread-title')).toHaveText('Renamed chat');
	await expect(list.locator(`[data-thread="${firstId}"]`)).toContainText('Renamed chat');

	// Second chat from the list's "New chat".
	await list.getByRole('link', { name: 'New chat' }).click();
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/new$`));
	await composer.fill('Second topic');
	await composer.press('Enter');
	await expect(page.getByTestId('assistant-message')).toContainText('Echo: Second topic');
	const secondId = page.url().split('/').pop()!;
	await expect(list.getByTestId('thread-item')).toHaveCount(2);
	await expect(list.locator(`[data-thread="${secondId}"]`)).toHaveAttribute('aria-current', 'page');

	// Search by title.
	await list.getByLabel('Search chats').fill('renamed');
	await expect(list.getByTestId('thread-item')).toHaveCount(1);
	await list.getByLabel('Search chats').fill('');

	// Open the first chat from the list and pin it.
	await list.locator(`[data-thread="${firstId}"]`).click();
	await expect(page).toHaveURL(firstUrl);
	await expect(page.getByTestId('user-message')).toHaveText('First topic');
	await page.getByRole('button', { name: 'Chat actions' }).click();
	await page.getByRole('menuitem', { name: 'Pin' }).click();
	await expect(list.getByTestId('pinned-threads').getByTestId('thread-item')).toHaveCount(1);
	await expect(list.getByTestId('pinned-threads')).toContainText('Renamed chat');
	await page.screenshot({ path: info.outputPath('threads.png') });

	// Export as markdown. The toast sits over the header's actions with the collapsed rail (and stays while hovered).
	await page.getByRole('button', { name: 'Close toast' }).click();
	const download = page.waitForEvent('download');
	await page.getByRole('button', { name: 'Chat actions' }).click();
	await page.getByRole('menuitem', { name: 'Export as Markdown' }).click();
	const file = await download;
	expect(file.suggestedFilename()).toBe('Renamed chat.md');
	const markdown = await readFile(await file.path(), 'utf8');
	expect(markdown).toContain('# Renamed chat');
	expect(markdown).toContain('## You\n\nFirst topic');
	expect(markdown).toContain('## Echo bot\n\nEcho: First topic');

	// Archive the second chat: it leaves the list and shows under "Show archived".
	await list.locator(`[data-thread="${secondId}"]`).click();
	await page.getByRole('button', { name: 'Chat actions' }).click();
	await page.getByRole('menuitem', { name: 'Archive' }).click();
	await expect(page.getByText('Chat archived')).toBeVisible();
	await expect(page).toHaveURL(firstUrl); // the agent page opens the latest active chat
	await expect(list.getByTestId('thread-item')).toHaveCount(1);
	await list.getByLabel('Show archived').check();
	await expect(list.getByTestId('thread-item')).toHaveCount(1);
	await expect(list.locator(`[data-thread="${secondId}"]`)).toBeVisible();
	await list.getByLabel('Show archived').uncheck();

	// Delete the first chat; with no active chat left the agent page opens a new one.
	await page.getByRole('button', { name: 'Chat actions' }).click();
	await page.getByRole('menuitem', { name: 'Delete chat' }).click();
	await page.getByRole('dialog').getByRole('button', { name: 'Delete chat' }).click();
	await expect(page.getByText('Chat deleted')).toBeVisible();
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/new$`));
	await expect(list.getByText('No chats yet.')).toBeVisible();

	// Below the desktop breakpoint the list is a sheet.
	await page.setViewportSize({ width: 390, height: 800 });
	await expect(list).toBeHidden();
	await page.getByRole('button', { name: 'Chats' }).click();
	const sheet = page.getByRole('dialog');
	await expect(sheet.getByTestId('thread-list')).toBeVisible();
	await sheet.getByLabel('Show archived').check();
	await sheet.locator(`[data-thread="${secondId}"]`).click();
	await expect(sheet).toBeHidden();
	await expect(page.getByTestId('user-message')).toHaveText('Second topic');
	await page.screenshot({ path: info.outputPath('threads-mobile.png') });
});
