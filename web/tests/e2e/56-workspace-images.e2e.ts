import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Issue 33 (spec 06 §9.1, spec 19 §6.3): an answer's markdown names an image in the agent's workspace. The server copies
// it when the message is sealed, so it shows as a thumbnail that opens in full size; a missing file stays text.

const headers = { 'X-Otomo-Client': 'web' };
const png = readFileSync(fileURLToPath(new URL('../../../docs/images/room.png', import.meta.url)));

test('workspace images in an answer show as thumbnails', async ({ page }, info) => {
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Chart maker', 'workspace-images', {
		sandbox: true
	});
	const sandboxes = (await (
		await page.request.get(`/api/sandboxes?agentId=${agent.id}`, { headers })
	).json()) as { id: string }[];
	const written = await page.request.put(
		`/api/sandboxes/${sandboxes[0].id}/files/content?path=charts/sales.png`,
		{ headers: { ...headers, 'Content-Type': 'application/octet-stream' }, data: png }
	);
	expect(written.ok()).toBe(true);

	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Show me the sales');
	await composer.press('Enter');

	const answer = page.getByTestId('assistant-message');
	const image = answer.getByRole('img', { name: 'Sales chart' });
	await expect(image).toBeVisible();
	await expect(image).toHaveAttribute('src', /\/api\/files\/[0-9a-f-]{36}$/);
	await expect
		.poll(() => image.evaluate((el: HTMLImageElement) => el.naturalWidth))
		.toBeGreaterThan(1000);
	expect((await image.boundingBox())!.height).toBeLessThanOrEqual(320);
	await page.screenshot({ path: info.outputPath('workspace-image.png') });
	await expect(answer).toContainText('Image: Old chart');
	await expect(answer.locator('img')).toHaveCount(1);

	// The copy is otomo's own: it is still there when the file is gone from the workspace, also after a reload.
	await page.request.delete(`/api/sandboxes/${sandboxes[0].id}/data`, { headers });
	await page.reload();
	await expect(image).toBeVisible();
	await expect
		.poll(() => image.evaluate((el: HTMLImageElement) => el.naturalWidth))
		.toBeGreaterThan(1000);

	// A click opens the file itself in a new tab. (Not opened here: Chromium's own image page sets inline styles, which
	// the strict policy of /api/files refuses and the CSP check of these tests would report.)
	const link = answer.getByRole('link', { name: 'Sales chart' });
	await expect(link).toHaveAttribute('target', '_blank');
	const full = await page.request.get((await link.getAttribute('href'))!);
	expect(full.headers()['content-type']).toBe('image/png');
	expect((await full.body()).equals(png)).toBe(true);
});
