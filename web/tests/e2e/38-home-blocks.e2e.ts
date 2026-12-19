import type { APIRequestContext } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 26 HD-06: built-in blocks with live home data. A lead agent delegates to a helper and waits: the `agents` block
// shows it working and the `delegations` block the active delegation. Five `screen` blocks of a running headful
// computer stream four live screens (the per-tab budget) and show snapshots in the fifth.

const headers = { 'X-Otomo-Client': 'web' };

async function setHome(request: APIRequestContext, designId: string | null): Promise<void> {
	const current = await request.get('/api/preferences/home', { headers });
	const saved = await request.put('/api/preferences/home', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: { designId, phoneDesignId: null, kiosk: { hideRail: false } }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

async function writeDesign(
	request: APIRequestContext,
	name: string,
	blocks: unknown[]
): Promise<void> {
	const list = await request.get('/api/home/packs', { headers });
	const { items } = (await list.json()) as { items: { id: string; key: string }[] };
	const local = items.find((p) => p.key === 'local/local')!;
	const pack = await request.get(`/api/home/packs/${local.id}`, { headers });
	const written = await request.put(`/api/home/packs/${local.id}/files`, {
		headers: { ...headers, 'If-Match': pack.headers()['etag'] },
		data: {
			files: {
				[`designs/${name}.json`]: JSON.stringify({ title: name, layout: { kind: 'grid', blocks } })
			},
			changeNote: 'e2e'
		}
	});
	expect(written.ok(), await written.text()).toBe(true);
}

async function helperAgent(request: APIRequestContext): Promise<{ id: string; slug: string }> {
	const page = (await (await request.get('/api/agents?limit=200', { headers })).json()) as {
		items: { id: string; slug: string }[];
	};
	return (
		page.items.find((a) => a.slug === 'delegation-helper') ??
		(await scriptedAgent(request, 'Delegation helper', 'delegation-helper'))
	);
}

test('home blocks: live agents and delegations, the live screen budget', async ({ page }, info) => {
	await page.setViewportSize({ width: 1400, height: 1000 });
	await signIn(page, '/');
	expect((await helperAgent(page.request)).slug).toBe('delegation-helper');
	const lead = await scriptedAgent(page.request, 'Home lead', 'delegation-lead', {
		delegation: true
	});

	try {
		await writeDesign(page.request, 'e2e-blocks', [
			{ id: 'greeting', type: 'greeting', x: 0, y: 0, w: 6, h: 1 },
			{ id: 'clock', type: 'clock', x: 6, y: 0, w: 6, h: 1 },
			{ id: 'agents', type: 'agents', x: 0, y: 1, w: 6, h: 4, options: { view: 'list' } },
			{
				id: 'delegations',
				type: 'delegations',
				x: 6,
				y: 1,
				w: 6,
				h: 4,
				options: { layout: 'list' }
			}
		]);
		await setHome(page.request, 'local/local#e2e-blocks');
		await page.goto('/');
		await expect(page.getByTestId('home-greeting')).toBeVisible();
		const leadItem = page.locator(`[data-testid="home-agents-item"][data-agent="${lead.id}"]`);
		await expect(leadItem).not.toHaveAttribute('data-group', 'working');

		// The lead delegates and waits; the home updates without a reload.
		const thread = await page.request.post(`/api/agents/${lead.id}/submissions`, {
			headers,
			data: { requestId: crypto.randomUUID(), text: 'Summarize the release notes.' }
		});
		expect(thread.ok(), await thread.text()).toBe(true);
		await expect(leadItem).toHaveAttribute('data-group', 'working');
		const delegation = page.getByTestId('home-delegation').filter({ hasText: 'Home lead' });
		await expect(delegation).toContainText('Summarize the release notes in two sentences.');
		await expect(delegation).toContainText('Delegation helper');
		await page.screenshot({ path: info.outputPath('home-blocks.png') });

		// A running headful computer: four screens stream, the fifth shows snapshots.
		const surfer = await scriptedAgent(page.request, 'Home surfer', 'browser', {
			browser: 'Headful'
		});
		const browse = await page.request.post(`/api/agents/${surfer.id}/submissions`, {
			headers,
			data: { requestId: crypto.randomUUID(), text: 'Look at example.com' }
		});
		expect(browse.ok(), await browse.text()).toBe(true);
		await writeDesign(
			page.request,
			'e2e-screens',
			[0, 1, 2, 3, 4].map((i) => ({
				id: `screen-${i}`,
				type: 'screen',
				x: (i % 3) * 4,
				y: Math.floor(i / 3) * 3,
				w: 4,
				h: 3,
				options: { agent: surfer.id, mode: 'live', interval: 5 }
			}))
		);
		await setHome(page.request, 'local/local#e2e-screens');
		await page.goto('/');
		const screens = page.getByTestId('home-screen');
		await expect(screens).toHaveCount(5);
		await expect(screens.first()).toHaveAttribute('data-screen', 'live', { timeout: 30_000 });
		await expect(page.locator('[data-testid="home-screen"][data-mode="live"]')).toHaveCount(4);
		await expect(page.locator('[data-testid="home-screen"][data-mode="snapshot"]')).toHaveCount(1);
		await expect
			.poll(() =>
				page.evaluate(
					() =>
						[...document.querySelectorAll('[data-testid="home-screen"] img')].filter(
							(img) => (img as HTMLImageElement).naturalWidth > 0
						).length
				)
			)
			.toBe(5);
		await page.screenshot({ path: info.outputPath('home-screens.png') });
	} finally {
		await setHome(page.request, null);
	}
});
