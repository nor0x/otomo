import type { APIRequestContext } from '@playwright/test';
import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 26 HD-11: an agent drafts a home design without approval (D71), then asks to show it; the approval card shows
// the home page before and after as live home surfaces.

const headers = { 'X-Otomo-Client': 'web' };

async function setHome(request: APIRequestContext, designId: string | null): Promise<void> {
	const current = await request.get('/api/preferences/home', { headers });
	expect(current.ok()).toBe(true);
	const saved = await request.put('/api/preferences/home', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: { designId, phoneDesignId: null, kiosk: { hideRail: false } }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

test('home agent: a draft needs no approval, showing it asks with the design before and after', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1300, height: 1000 });
	await signIn(page, '/');
	await setHome(page.request, null);
	const agent = await scriptedAgent(page.request, `Home designer ${Date.now()}`, 'home-agent', {
		workspaceControl: true
	});
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Make me a wall.');
	await composer.press('Enter');

	// Only set_home_design asks: the draft was written before the card appears.
	const approval = page.locator('[data-testid="input-card"][data-kind="Approval"]');
	await expect(approval).toHaveCount(1);
	await expect(approval).toHaveAttribute('data-status', 'pending');
	await expect(approval.getByTestId('approval-summary')).toContainText(
		'Show the design local/local#agent-wall on your home page.'
	);
	const preview = approval.getByTestId('approval-preview');
	await expect(preview.getByTestId('preview-before')).toContainText('otomo/otomo#room');
	await expect(preview.getByTestId('preview-after')).toContainText('local/local#agent-wall');
	const after = preview.getByTestId('preview-after').getByTestId('approval-home-surface');
	await expect(after.getByRole('heading', { name: 'Made by an agent' })).toBeAttached();
	await expect(
		preview.getByTestId('preview-before').getByTestId('approval-home-surface')
	).toBeVisible();
	await expectAccessible(page, 'home design approval');
	await page.screenshot({ path: info.outputPath('home-approval.png') });
	await approval.getByTestId('approve').click();
	await expect(approval).toHaveAttribute('data-status', 'resolved');

	await page.goto('/');
	await expect(page.getByRole('heading', { name: 'Made by an agent' })).toBeVisible();

	await setHome(page.request, null);
});
