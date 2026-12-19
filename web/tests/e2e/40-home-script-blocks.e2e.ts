import type { APIRequestContext } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 26 HD-08: a script block runs in a sandboxed frame without network. It receives only the scopes its manifest
// declares, `fetch` fails inside it, an intent it did not declare is refused, storage keeps its value, and `compose`
// only fills in the composer: nothing is sent.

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

// The probe's `fetch` is refused by the frame's policy (connect-src 'none'); that violation is the point of the check.
test.use({ expectedCsp: /\/api\/home\/data\?scopes=inbox/ });

const probe = `
const out = {};
const show = () => (document.getElementById('out').textContent = JSON.stringify(out));
otomo.on('init', async (message) => {
  out.scopes = Object.keys(message.data).sort();
  out.agents = (message.data.agents || []).length > 0;
  out.instance = message.instanceId;
  out.tokens = typeof message.tokens === 'object';
  try {
    await fetch('/api/home/data?scopes=inbox');
    out.fetch = 'allowed';
  } catch {
    out.fetch = 'blocked';
  }
  try {
    await otomo.intent('openUrl', { url: 'https://example.com' });
    out.openUrl = 'allowed';
  } catch (error) {
    out.openUrl = error.message;
  }
  await otomo.storage.set({ visits: 1 });
  out.storage = await otomo.storage.get();
  out.done = true;
  show();
});
document.getElementById('compose').addEventListener('click', () => {
  otomo.intent('compose', { agent: document.body.dataset.agent, text: 'Hello from the probe' });
});
otomo.ready();
`;

test('home script blocks: scopes, no network, intents, storage and compose', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const agent = await scriptedAgent(page.request, `Probe target ${Date.now()}`, 'echo');
	await writeLocal(page.request, {
		'blocks/probe/block.json': JSON.stringify({
			title: 'Probe',
			entry: 'index.html',
			data: ['agents', 'user'],
			intents: ['compose', 'navigate'],
			storage: true
		}),
		'blocks/probe/index.html': `<!doctype html><html><head><link rel="stylesheet" href="probe.css"></head><body data-agent="${agent.id}"><pre id="out">waiting</pre><button id="compose">Compose</button><script src="probe.js"></script></body></html>`,
		'blocks/probe/probe.js': probe,
		'blocks/probe/probe.css': 'body { font-family: sans-serif; }',
		'designs/e2e-script.json': JSON.stringify({
			title: 'E2E script',
			layout: {
				kind: 'grid',
				blocks: [{ id: 'probe', type: 'script:probe', x: 0, y: 0, w: 12, h: 4 }]
			}
		})
	});

	// Nothing is sent: watch for messages to the agent.
	const sent: string[] = [];
	page.on('request', (request) => {
		if (request.method() === 'POST' && /\/submissions$/.test(request.url()))
			sent.push(request.url());
	});

	try {
		await setHome(page.request, 'local/local#e2e-script');
		await page.goto('/');
		await expect(page.getByTestId('home-script')).toHaveAttribute('data-state', 'ready');
		const frame = page.frameLocator('[data-testid="home-script-frame"]');
		await expect(frame.locator('#out')).toContainText('"done":true');
		const out = JSON.parse((await frame.locator('#out').textContent())!) as Record<string, unknown>;
		expect(out.scopes).toEqual(['agents', 'user']);
		expect(out.agents).toBe(true);
		expect(out.fetch).toBe('blocked');
		expect(out.openUrl).toBe('intent_not_declared');
		expect(out.storage).toEqual({ visits: 1 });
		expect(out.instance).toBe('local/local#e2e-script/probe');

		// compose: the composer of a new thread holds the text; nothing was sent.
		await frame.getByRole('button', { name: 'Compose' }).click();
		await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/new`));
		await expect(page.getByLabel('Message', { exact: true })).toHaveValue('Hello from the probe');
		expect(sent).toEqual([]);
	} finally {
		await setHome(page.request, null);
	}
});
