import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 27 OU-05: an openui block in a streamed answer renders as a UI (script tests/e2e/scripts/openui.json). It
// grows in place, its query runs only once the block is complete, it works under the production CSP (the fixture
// fails on any violation), sends no request to another host, and the XSS strings in it render inert.

declare global {
	interface Window {
		__xss?: number;
	}
}

test('openui: a streamed block renders as a UI', async ({ page, baseURL }) => {
	const foreign: string[] = [];
	page.on('request', (request) => {
		const url = new URL(request.url());
		if (url.protocol.startsWith('http') && url.host !== new URL(baseURL!).host)
			foreign.push(url.href);
	});
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Scripted UI', 'openui');

	await page.goto(`/agents/${agent.id}`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Show me my agents');
	await composer.press('Enter');

	const answer = page.getByTestId('assistant-message');
	const block = answer.getByTestId('openui-block');

	// While the block streams it is one node that grows: mark it and check the mark at the end.
	await expect(block).toBeVisible();
	await expect(answer).toHaveAttribute('data-state', 'Streaming');
	await block.evaluate((el) => ((el as unknown as { __mark: boolean }).__mark = true));

	// The query has not run while the block streams: the stat shows the query's default.
	const stat = block.locator('[data-ou="Stat"]');
	await expect(stat).toBeVisible();
	await expect(stat).toContainText('0');
	await expect(answer).toHaveAttribute('data-state', 'Streaming');

	await expect(answer).toHaveAttribute('data-state', 'Sealed');
	expect(await block.evaluate((el) => (el as unknown as { __mark?: boolean }).__mark)).toBe(true);
	await expect(answer.getByTestId('openui-block')).toHaveCount(1);
	await expect(answer.getByTestId('openui-error')).toHaveCount(0);

	// Once the block is complete the query runs: there are agents (this one at least).
	await expect(stat.locator('p').nth(1)).toHaveText(/^[1-9]\d*$/);

	// XSS strings in Heading, Text, a Table cell and Image.src are inert.
	await expect(block.locator('[data-ou="Heading"]')).toContainText('Agents overview');
	await expect(block.locator('[data-ou="Text"] strong')).toHaveText('Bold');
	await expect(block.locator('[data-ou="Table"]')).toContainText('Plain row');
	await expect(
		block.locator('script, img[src="x"], [onerror], a[href^="javascript:"]')
	).toHaveCount(0);
	await expect(block.locator('[data-ou="Image"] img')).toHaveCount(0);

	// openui-js is a script: it shows as code and never runs.
	await expect(answer.locator('.md-code[data-lang="openui-js"]')).toContainText('window.__xss = 6');
	await page.waitForTimeout(300);
	expect(await page.evaluate(() => window.__xss)).toBeUndefined();

	// After a reload the block renders from the transcript, with its data.
	await page.reload();
	await expect(page.getByTestId('openui-block')).toBeVisible();
	await expect(page.locator('[data-ou="Stat"] p').nth(1)).toHaveText(/^[1-9]\d*$/);
	expect(await page.evaluate(() => window.__xss)).toBeUndefined();

	expect(foreign, 'requests to other hosts').toEqual([]);
});
