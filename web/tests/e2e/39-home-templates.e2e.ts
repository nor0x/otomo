import type { APIRequestContext } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 26 HD-07: a template design renders with home data. What could run script (`<script>`, `onclick`,
// `javascript:`) is gone; links ask before leaving otomo; Approve in a templated room opens the unthemed dialog
// outside the surface; a block keeps its state when the data re-renders the template.

const headers = { 'X-Otomo-Client': 'web' };

async function setHome(request: APIRequestContext, designId: string | null): Promise<void> {
	const current = await request.get('/api/preferences/home', { headers });
	const saved = await request.put('/api/preferences/home', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: { designId, phoneDesignId: null, kiosk: { hideRail: false } }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

async function writeLocal(
	request: APIRequestContext,
	files: Record<string, string>
): Promise<void> {
	const list = await request.get('/api/home/packs', { headers });
	const { items } = (await list.json()) as { items: { id: string; key: string }[] };
	const local = items.find((p) => p.key === 'local/local')!;
	const pack = await request.get(`/api/home/packs/${local.id}`, { headers });
	const written = await request.put(`/api/home/packs/${local.id}/files`, {
		headers: { ...headers, 'If-Match': pack.headers()['etag'] },
		data: { files, changeNote: 'e2e' }
	});
	expect(written.ok(), await written.text()).toBe(true);
}

const template = `
<header class="hud">
  <h1 data-testid="tpl-greeting">{{ user.greeting }}, {{ user.name }}</h1>
  <p data-testid="tpl-inbox">{{ inbox.count }} waiting</p>
  <span class="slot" onclick="window.pwned = 1">click</span>
  <a href="javascript:window.pwned = 2">bad link</a>
  <a href="https://example.com/docs" data-testid="tpl-docs">Docs</a>
  <otomo-link to="inbox" data-testid="tpl-to-inbox">Inbox</otomo-link>
</header>
<script>window.pwned = 3</script>
<otomo-block type="room" id="room" frame="none"></otomo-block>
`;

test('home templates: sanitized output, links, the approval dialog and block state', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 1000 });
	await signIn(page, '/');
	const approver = await scriptedAgent(
		page.request,
		`Template approver ${Date.now()}`,
		'approvals',
		{
			approvals: true,
			sandbox: true,
			builtins: ['ask_user', 'shell']
		}
	);
	await writeLocal(page.request, {
		'designs/e2e-party.json': JSON.stringify({
			title: 'E2E party',
			layout: { kind: 'template', template: 'designs/e2e-party.liquid' }
		}),
		'designs/e2e-party.liquid': template
	});

	try {
		await setHome(page.request, 'local/local#e2e-party');
		await page.goto('/');
		const surface = page.getByTestId('home-surface');
		await expect(surface.getByTestId('tpl-greeting')).toContainText(
			/Good (morning|afternoon|evening)/
		);
		await expect(surface.getByTestId('room')).toBeVisible();

		// Nothing that runs script survives.
		const html = await surface.getByTestId('home-template').innerHTML();
		expect(html).not.toMatch(/<script|onclick|javascript:/i);
		await surface.getByText('click').click();
		await surface.getByText('bad link').click();
		expect(await page.evaluate(() => (window as { pwned?: number }).pwned)).toBeUndefined();

		// Links: a route goes there; an external link asks first.
		await expect(surface.getByTestId('tpl-to-inbox')).toHaveAttribute('href', '/inbox');
		await surface.getByTestId('tpl-docs').click();
		await expect(page.getByTestId('home-open-url')).toContainText('example.com');
		await expect(page.getByTestId('home-open-url-href')).toHaveText('https://example.com/docs');
		await page.getByRole('button', { name: 'Cancel' }).click();
		await expect(page.getByTestId('home-open-url')).toHaveCount(0);

		// A block keeps its state: text typed into the room's composer survives the re-render the approval brings.
		const composer = surface.getByLabel('Message your crew');
		await composer.fill('draft that must survive');
		const response = await page.request.post(`/api/agents/${approver.id}/submissions`, {
			headers,
			data: { requestId: `tpl-${approver.id}`, text: 'Run the tests and deploy.', attachments: [] }
		});
		expect(response.ok()).toBe(true);
		const need = surface.locator(
			`[data-testid="room-agent"][data-agent="${approver.id}"][data-group="needs"]`
		);
		await expect(need.getByTestId('room-need')).toContainText('shell');
		await expect(surface.getByTestId('tpl-inbox')).not.toHaveText('0 waiting');
		await expect(composer).toHaveValue('draft that must survive');

		// Approve in a templated room: the unthemed dialog outside the surface answers.
		await need.getByTestId('room-approve').click();
		const dialog = page.getByTestId('home-approval-dialog');
		await expect(dialog).toBeVisible();
		await expect(surface.getByTestId('home-approval-dialog')).toHaveCount(0);
		await page.screenshot({ path: info.outputPath('template-approval.png') });
		await dialog.getByRole('button', { name: 'Approve', exact: true }).click();
		await expect(dialog).toHaveCount(0);
		await expect(need.getByTestId('room-need')).toContainText('Which regions', { timeout: 15_000 });
	} finally {
		await setHome(page.request, null);
	}
});
