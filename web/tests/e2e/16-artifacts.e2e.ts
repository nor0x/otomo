import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { fakeConnection, scriptedAgent, signIn } from './helpers.ts';

// Spec 14 OT-09: a scripted agent publishes the fixture artifacts of every kind (tests/fixtures/artifacts) from its
// fake sandbox. The chat shows artifact cards that open the side panel; every kind's renderer shows its file; HTML
// runs in a sandboxed iframe that cannot reach otomo; the gallery filters by kind, pin and title.

const fixtures = fileURLToPath(new URL('../../../tests/fixtures/artifacts/', import.meta.url));
const headers = { 'X-Otomo-Client': 'web' };

function filesUnder(dir: string): string[] {
	return readdirSync(dir).flatMap((name) => {
		const path = join(dir, name);
		return statSync(path).isDirectory() ? filesUnder(path) : [path];
	});
}

async function uploadFixtures(request: APIRequestContext, agentId: string): Promise<void> {
	const sandboxes = (await (
		await request.get(`/api/sandboxes?agentId=${agentId}`, { headers })
	).json()) as { id: string }[];
	const id = sandboxes[0].id;
	for (const file of filesUnder(fixtures).filter(
		(f) => !f.endsWith('README.md') || f.includes('/app/')
	)) {
		const path = `/home/agent/workspace/artifacts/${relative(fixtures, file)}`;
		const response = await request.put(
			`/api/sandboxes/${id}/files/content?path=${encodeURIComponent(path)}`,
			{ headers, data: readFileSync(file) }
		);
		expect(response.ok(), `${path} → ${response.status()}`).toBe(true);
	}
}

async function openCard(page: Page, title: string) {
	await page.getByTestId('artifact-card').filter({ hasText: title }).click();
	const viewer = page.getByTestId('artifact-panel').getByTestId('artifact-viewer');
	await expect(viewer.getByRole('heading', { level: 2, name: title })).toBeVisible();
	return viewer;
}

test('artifacts of every kind: chat cards, side panel renderers, gallery and page', async ({
	page
}, info) => {
	await signIn(page, '/artifacts');
	await expect(page.getByText('No artifacts yet')).toBeVisible();
	const connectionId = await fakeConnection(page.request);
	const agent = await scriptedAgent(page.request, 'Publisher', 'artifacts', {
		builtins: ['publish_artifact'],
		sandbox: true
	});
	await uploadFixtures(page.request, agent.id);

	// The run publishes eleven artifacts; each becomes a card in the chat.
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Publish the deliverables.');
	await composer.press('Enter');
	await expect(page.getByText('All eleven artifacts are published.')).toBeVisible({
		timeout: 30_000
	});
	await expect(page.getByTestId('artifact-card')).toHaveCount(11);
	await expect(page.getByTestId('placeholder-card')).toHaveCount(0);

	// Markdown: the chat's renderer.
	let viewer = await openCard(page, 'Quarterly notes');
	await expect(viewer.getByTestId('artifact-markdown').locator('table')).toBeVisible();
	await expect(viewer.getByTestId('artifact-markdown')).toContainText('every region');
	await page.screenshot({ path: info.outputPath('panel-markdown.png') });

	// Code: file tree and highlighted files.
	viewer = await openCard(page, 'Counter app');
	await expect(viewer.getByRole('tree')).toContainText('main.ts');
	await viewer.getByRole('button', { name: 'main.ts' }).click();
	const code = viewer.getByTestId('artifact-code');
	await expect(code).toHaveAttribute('data-path', 'src/main.ts');
	await expect(code.locator('.shiki')).toBeVisible();
	await expect(code).toContainText('addEventListener');
	await expect(viewer.getByRole('button', { name: 'Download zip' })).toBeVisible();

	// Chart: vega-embed draws the spec.
	viewer = await openCard(page, 'Sales chart');
	await expect(viewer.getByTestId('artifact-chart')).toHaveAttribute('data-state', 'ready');
	await expect(viewer.getByTestId('artifact-chart').locator('canvas')).toBeVisible();

	// HTML: sandboxed iframe from the files endpoint; its scripts run but cannot reach otomo.
	viewer = await openCard(page, 'Landing page');
	const frame = viewer.getByTestId('artifact-html');
	await expect(frame).toHaveAttribute('sandbox', 'allow-scripts');
	expect(await frame.getAttribute('sandbox')).not.toContain('allow-same-origin');
	const inner = page.frameLocator('[data-testid="artifact-html"]');
	await expect(inner.getByRole('heading', { name: 'Hello from an HTML artifact' })).toBeVisible();
	await expect(inner.locator('#probe')).toHaveText(
		'Scripts ran. Parent reachable: false. Cookies: blocked.'
	);
	await page.screenshot({ path: info.outputPath('panel-html.png') });

	// PDF: pdf.js renders the page.
	viewer = await openCard(page, 'Report PDF');
	await expect(viewer.getByTestId('artifact-pdf').locator('canvas[data-page="1"]')).toBeVisible();
	await expect(viewer.getByTestId('artifact-pdf')).toContainText('1 page(s)');

	// Office files: no preview in the fake sandbox (no office-convert), so a download.
	for (const title of ['Report document', 'Sales sheet', 'Sales deck']) {
		viewer = await openCard(page, title);
		await expect(viewer.getByTestId('artifact-office')).toContainText('There is no preview');
		await expect(viewer.getByTestId('artifact-download-prompt')).toBeVisible();
	}

	// JSON: a tree whose values are text, never markup.
	viewer = await openCard(page, 'Order data');
	const json = viewer.getByTestId('artifact-json');
	await expect(json).toContainText('customer');
	await expect(json).toContainText('"<img src=x onerror=alert(1)>"');
	await expect(json.locator('img')).toHaveCount(0);

	// Custom: by MIME type, here an image.
	viewer = await openCard(page, 'Logo');
	await expect(viewer.getByTestId('artifact-image')).toBeVisible();

	// The panel's list: the thread's artifacts, newest first; pin one there.
	viewer = await openCard(page, 'Inline summary');
	await expect(viewer.getByTestId('artifact-markdown')).toContainText('Published from content');
	await viewer.getByRole('button', { name: 'Pin' }).click();
	await expect(viewer.getByRole('button', { name: 'Unpin' })).toBeVisible();
	await page.getByRole('button', { name: 'All artifacts of this thread' }).click();
	await expect(page.getByTestId('artifact-panel-item')).toHaveCount(11);
	await expect(page.getByTestId('artifact-panel-item').first()).toContainText('Inline summary');

	// "Add to knowledge base" copies the file into a base.
	const kb = (await (
		await page.request.post('/api/knowledge-bases', {
			headers,
			data: { name: 'Artifact base', embeddingModel: { connectionId, modelId: 'embed' } }
		})
	).json()) as { id: string };
	await page.getByTestId('artifact-panel-item').filter({ hasText: 'Quarterly notes' }).click();
	await page.getByRole('button', { name: 'Add to knowledge base' }).click();
	await page.getByLabel('Knowledge base', { exact: true }).selectOption({ label: 'Artifact base' });
	await page.getByRole('button', { name: 'Add', exact: true }).click();
	await expect(page.getByText('Added to Artifact base.')).toBeVisible();
	const documents = (await (
		await page.request.get(`/api/knowledge-bases/${kb.id}/documents`, { headers })
	).json()) as { items: { sourceKind: string }[] };
	expect(documents.items.map((d) => d.sourceKind)).toEqual(['Artifact']);

	// The header button and `/artifacts` open the list too.
	await page
		.getByTestId('artifact-panel')
		.getByRole('button', { name: 'All artifacts of this thread' })
		.click();
	await composer.fill('/artifacts');
	await composer.press('Enter');
	await expect(page.getByTestId('artifact-panel-item')).toHaveCount(11);

	// Gallery: filters and search; the card opens the artifact page.
	await page.goto('/artifacts');
	await expect(page.getByTestId('artifact-gallery-card')).toHaveCount(11);
	await page.screenshot({ path: info.outputPath('gallery.png'), fullPage: true });
	await page.getByLabel('Kind').selectOption({ label: 'Chart' });
	await expect(page.getByTestId('artifact-gallery-card')).toHaveCount(1);
	await page.getByLabel('Kind').selectOption({ label: 'All kinds' });
	await page.getByLabel('Pinned only').check();
	await expect(page.getByTestId('artifact-gallery-card')).toHaveCount(1);
	await expect(page.getByTestId('artifact-gallery-card')).toContainText('Inline summary');
	await page.getByLabel('Pinned only').uncheck();
	await page.getByLabel('Search by title').fill('sales');
	await expect(page.getByTestId('artifact-gallery-card')).toHaveCount(3);
	await page.getByTestId('artifact-gallery-card').filter({ hasText: 'Sales chart' }).click();
	await expect(page).toHaveURL(/\/artifacts\/[0-9a-f-]{36}$/);
	await expect(page.getByTestId('artifact-chart')).toHaveAttribute('data-state', 'ready');

	// Archive, then delete (only archived artifacts can be deleted).
	await page.getByRole('button', { name: 'More actions' }).click();
	await page.getByRole('menuitem', { name: 'Archive' }).click();
	await expect(page.getByText('Artifact archived.')).toBeVisible();
	await page.getByRole('button', { name: 'More actions' }).click();
	await page.getByRole('menuitem', { name: 'Delete' }).click();
	await page.getByRole('dialog').getByRole('button', { name: 'Delete' }).click();
	await expect(page).toHaveURL(/\/artifacts$/);
	await page.getByLabel('Search by title').fill('sales');
	await expect(page.getByTestId('artifact-gallery-card')).toHaveCount(2);
});
