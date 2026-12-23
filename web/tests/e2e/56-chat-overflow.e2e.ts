import { expect, test, type Locator, type Page } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Issue 38: the message list scrolls vertically only. Content wider than the chat column wraps, or scrolls inside its
// own box (script tests/e2e/scripts/chat-wide.json).

const longUrl = `https://example.com/${'0123456789abcdef'.repeat(20)}`;

const widths = [
	{ name: 'desktop', width: 1280, height: 900 },
	{ name: 'mobile', width: 390, height: 844 }
];

/** `scrollWidth` counts overflowing content also when `overflow-x` hides it, so this fails for cut-off content too. */
async function expectNoSidewaysScroll(page: Page): Promise<void> {
	const list = page.getByTestId('message-list');
	await expect(list).toHaveCSS('overflow-x', 'hidden');
	for (const { name, width, height } of widths) {
		await page.setViewportSize({ width, height });
		await expect
			.poll(() => list.evaluate((el) => el.scrollWidth - el.clientWidth), {
				message: `message list overflow, ${name}`
			})
			.toBeLessThanOrEqual(0);
	}
}

async function expectOwnScroll(box: Locator): Promise<void> {
	await expect
		.poll(() =>
			box.evaluate((el) => {
				el.scrollLeft = 50;
				const scrolled = el.scrollLeft;
				el.scrollLeft = 0;
				return scrolled;
			})
		)
		.toBe(50);
}

test('chat: wide content never makes the message list scroll sideways', async ({ page }, info) => {
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Wide chat', 'chat-wide', {
		approvals: true,
		sandbox: true,
		ui: true,
		builtins: ['ask_user', 'update_plan', 'web_fetch', 'shell']
	});
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill(`Read ${longUrl}`);
	await composer.press('Enter');

	// The user's message, reasoning, text and a pending approval.
	const approval = page.locator('[data-testid="input-card"][data-kind="Approval"]');
	await expect(approval).toHaveAttribute('data-status', 'pending');
	await page.getByTestId('reasoning-toggle').click();
	await expect(page.getByTestId('reasoning')).toBeVisible();
	await expectNoSidewaysScroll(page);
	await page.screenshot({ path: info.outputPath('wide-approval.png') });
	await approval.getByTestId('approve').click();
	await expect(approval).toHaveCount(2);
	await expect(approval.last()).toContainText('web_fetch');
	await approval.last().getByTestId('approve').click();

	// The answer with its table, code, image and UI, the pinned plan, and a pending question.
	const question = page.locator('[data-testid="input-card"][data-kind="Question"]');
	await expect(question).toHaveAttribute('data-status', 'pending');
	const answer = page.getByTestId('assistant-message').last();
	await expect(answer.locator('.md-code[data-highlighted]').first()).toBeVisible();
	await expect(answer.locator('[data-ou="Table"]')).toBeVisible();
	const image = answer.getByAltText('A wide image');
	await image.scrollIntoViewIfNeeded(); // Images load lazily.
	await expect
		.poll(() => image.evaluate((el) => (el as HTMLImageElement).naturalWidth))
		.toBeGreaterThan(1280);

	// The arguments and results of the tool calls.
	for (const tool of ['shell', 'web_fetch']) {
		const call = page.locator(`[data-testid="tool-call"][data-tool="${tool}"]`);
		await call.getByRole('button').first().click();
		await expect(call.getByTestId('tool-call-details')).toBeVisible();
	}
	await expectNoSidewaysScroll(page);
	await page.screenshot({ path: info.outputPath('wide-question.png') });

	// Wide tables and code scroll inside their own box.
	await expectOwnScroll(answer.locator('.md > .md-block > table').first());
	await expectOwnScroll(answer.locator('.md > .md-block > .md-code pre').first());
	await expectOwnScroll(answer.locator('[data-ou="Table"] table'));
	await expectOwnScroll(answer.locator('[data-ou="Code"] pre'));

	// Once answered, everything is collapsed to its summary.
	await question.getByTestId('option-yes').click();
	await expect(question).toHaveAttribute('data-status', 'resolved');
	await expect(page.getByText('All read.')).toBeVisible();
	await expectNoSidewaysScroll(page);
});
