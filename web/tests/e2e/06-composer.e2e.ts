import { expect, test, type Page } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 19 UI-10: the composer — attachments (button, drop, paste), slash menu, @ agent picker,
// steer / queue while a run is active, and stop. The script tests/e2e/scripts/slow.json streams for ~16 s.

const png1x1 = Buffer.from(
	'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==',
	'base64'
);

/** Fires drop (or paste) with files, as the browser would for a drag from the desktop. */
async function dispatchFiles(
	page: Page,
	selector: string,
	kind: 'drop' | 'paste',
	files: { name: string; type: string; base64: string }[]
) {
	await page.evaluate(
		({ selector, kind, files }) => {
			const target = document.querySelector(selector)!;
			const data = new DataTransfer();
			for (const f of files) {
				const bytes = Uint8Array.from(atob(f.base64), (c) => c.charCodeAt(0));
				data.items.add(new File([bytes], f.name, { type: f.type }));
			}
			if (kind === 'paste') {
				target.dispatchEvent(
					new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true })
				);
				return;
			}
			for (const type of ['dragenter', 'dragover', 'drop'])
				target.dispatchEvent(
					new DragEvent(type, { dataTransfer: data, bubbles: true, cancelable: true })
				);
		},
		{ selector, kind, files }
	);
}

test('composer: slash commands, @ mentions, attachments, steer, queue and stop', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Slow worker', 'slow');
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	const menu = page.getByTestId('composer-menu');

	// Slash menu: filters as you type; /trace opens the trace beside the chat (spec 18).
	await composer.fill('/');
	await expect(menu.getByRole('option')).toHaveCount(8);
	await composer.pressSequentially('tr');
	await expect(menu.getByRole('option')).toHaveCount(1);
	await expect(menu.getByRole('option')).toContainText('/trace');
	await composer.press('Enter');
	const panel = page.getByTestId('right-panel');
	await expect(panel.getByTestId('trace-panel')).toContainText('Send a message to see its trace');
	await expect(composer).toHaveValue('');
	await panel.getByRole('button', { name: 'Close' }).click();
	await expect(panel.getByTestId('trace-panel')).toBeHidden();

	// Esc closes the menu.
	await composer.fill('/');
	await expect(menu).toBeVisible();
	await composer.press('Escape');
	await expect(menu).toBeHidden();
	await composer.fill('');

	// @ picker inserts the agent's slug.
	await composer.pressSequentially('Ask @slow');
	await expect(menu.getByRole('option')).toHaveCount(1);
	await expect(menu.getByRole('option')).toContainText('Slow worker');
	await composer.press('Enter');
	await expect(composer).toHaveValue(`Ask @${agent.slug} `);
	await composer.fill('');

	// Attachments: the button (file chooser), drop on the chat and paste of an image.
	const chooser = page.waitForEvent('filechooser');
	await page.getByRole('button', { name: 'Attach files' }).click();
	await (
		await chooser
	).setFiles({ name: 'notes.txt', mimeType: 'text/plain', buffer: Buffer.from('hello') });
	await dispatchFiles(page, '[data-testid="chat"]', 'drop', [
		{ name: 'data.csv', type: 'text/csv', base64: Buffer.from('a,b\n1,2').toString('base64') }
	]);
	await dispatchFiles(page, '[data-testid="composer"] textarea', 'paste', [
		{ name: 'pixel.png', type: 'image/png', base64: png1x1.toString('base64') }
	]);
	const chips = page.getByTestId('attachment');
	await expect(chips).toHaveCount(3);
	await expect(chips.and(page.locator('[data-status="done"]'))).toHaveCount(3);
	await expect(chips.nth(0)).toContainText('notes.txt');
	await expect(chips.nth(1)).toContainText('data.csv');
	await expect(chips.nth(2)).toContainText('pixel.png');

	// Removing a chip drops it from the message.
	await page.getByRole('button', { name: 'Remove data.csv' }).click();
	await expect(chips).toHaveCount(2);

	await composer.fill('Start working');
	await page.screenshot({ path: info.outputPath('composer-attachments.png') });
	await composer.press('Enter');
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/[0-9a-f-]+$`));
	const first = page.getByTestId('user-message').first();
	await expect(first).toContainText('Start working');
	await expect(first.getByTestId('attachment-chip')).toContainText('notes.txt');
	await expect(first.locator('img[alt="pixel.png"]')).toBeVisible();
	await expect(chips).toHaveCount(0);

	// While the run streams, Enter steers it.
	await expect(page.getByTestId('assistant-message').first()).toContainText('Working on step 1.');
	await expect(page.getByRole('button', { name: 'Stop', exact: true })).toBeVisible();
	await composer.fill('Focus on step 3');
	await expect(page.getByRole('button', { name: 'Steer' })).toBeEnabled();
	await composer.press('Enter');
	await expect(
		page.getByTestId('user-message').filter({ hasText: 'Focus on step 3' })
	).toBeVisible();

	// "Queue instead" from the send menu.
	await composer.fill('Afterwards, summarize');
	await page.getByRole('button', { name: 'More send options' }).click();
	await page.getByRole('menuitem', { name: 'Queue instead' }).click();
	await expect(
		page.getByTestId('user-message').filter({ hasText: 'Afterwards, summarize' })
	).toBeVisible();
	await page.screenshot({ path: info.outputPath('composer-running.png') });

	// Stop: the streaming answer is sealed as aborted. The queued run starts next; stop it too.
	await page.getByRole('button', { name: 'Stop', exact: true }).click();
	await expect(page.getByTestId('aborted').first()).toBeVisible();
	await expect(async () => {
		const stop = page.getByRole('button', { name: 'Stop', exact: true });
		if (await stop.isVisible()) await stop.click();
		await expect(page.getByTestId('run-status')).toBeHidden({ timeout: 1_000 });
	}).toPass({ timeout: 20_000 });
	await expect(page.getByRole('button', { name: 'Send' })).toBeVisible();

	// /new opens an empty chat.
	await composer.fill('/new');
	await composer.press('Enter');
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/new$`));
});

test('composer: unsent text stays with its chat until it is sent or cleared', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Draft keeper', 'echo');
	const other = await scriptedAgent(page.request, 'Draft neighbor', 'echo');
	const newChat = `/agents/${agent.id}/threads/new`;
	await page.goto(newChat);
	const composer = page.getByLabel('Message', { exact: true });
	const list = page.getByTestId('thread-list');
	const openNew = () => list.getByRole('link', { name: 'New chat' }).click();

	// Sending from the new chat leaves no draft there.
	await composer.fill('First topic');
	await composer.press('Enter');
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/[0-9a-f-]{36}$`));
	const threadUrl = page.url();
	const thread = list.locator(`[data-thread="${threadUrl.split('/').at(-1)}"]`);
	await expect(page.getByTestId('assistant-message').first()).toContainText('Echo: First topic');
	await expect(composer).toHaveValue('');
	await composer.fill('Reply in the thread');

	// The new chat and the thread each keep their own text.
	await openNew();
	await expect(page).toHaveURL(new RegExp(`${newChat}$`));
	await expect(composer).toHaveValue('');
	await composer.fill('Half a thought');
	await thread.click();
	await expect(page).toHaveURL(threadUrl);
	await expect(composer).toHaveValue('Reply in the thread');
	await openNew();
	await expect(composer).toHaveValue('Half a thought');

	// The caret is at the end, so typing goes on where it stopped; a reload keeps the text too.
	await expect(composer).toBeFocused();
	await page.keyboard.type(' more');
	await expect(composer).toHaveValue('Half a thought more');
	await page.reload();
	await expect(composer).toHaveValue('Half a thought more');

	// Another agent's new chat has its own box.
	await page.goto(`/agents/${other.id}/threads/new`);
	await expect(composer).toHaveValue('');
	await page.goto(newChat);
	await expect(composer).toHaveValue('Half a thought more');

	// Sent or cleared text does not come back.
	await composer.fill('');
	await thread.click();
	await expect(composer).toHaveValue('Reply in the thread');
	await composer.press('Enter');
	await expect(
		page.getByTestId('user-message').filter({ hasText: 'Reply in the thread' })
	).toBeVisible();
	await expect(composer).toHaveValue('');
	await openNew();
	await expect(page).toHaveURL(new RegExp(`${newChat}$`));
	await expect(composer).toHaveValue('');
	await thread.click();
	await expect(page).toHaveURL(threadUrl);
	await expect(composer).toHaveValue('');
});
