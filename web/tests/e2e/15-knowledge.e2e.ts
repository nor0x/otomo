import { fileURLToPath } from 'node:url';
import { expect, test } from '@playwright/test';
import { fakeConnection, scriptedAgent, signIn } from './helpers.ts';

// Spec 11 KN-10: create a knowledge base on the Fake provider's embedding model, upload a fixture PDF, watch its
// status turn Ready live, find it in the search playground and attach the base to an agent.

const fixture = fileURLToPath(
	new URL('../../../tests/fixtures/knowledge/otters.pdf', import.meta.url)
);

test('upload a document, wait for Ready and find it in the search playground', async ({
	page
}, info) => {
	await signIn(page, '/knowledge');
	await fakeConnection(page.request);
	await page.reload();

	await page.getByRole('button', { name: 'New knowledge base' }).first().click();
	const dialog = page.getByTestId('new-knowledge-base-dialog');
	await dialog.getByLabel('Name').fill('Field guides');
	await dialog.getByTestId('model-picker').click();
	await page.getByRole('option', { name: /Fake embeddings/ }).click();
	await dialog.getByRole('button', { name: 'Create' }).click();
	await expect(page).toHaveURL(/\/knowledge\/[0-9a-f-]{36}$/);
	await expect(page.getByRole('heading', { name: 'Field guides' })).toBeVisible();
	await expect(page.getByTestId('knowledge-status').first()).toHaveText('Ready');

	await page.getByTestId('knowledge-file-input').setInputFiles(fixture);
	const row = page.getByTestId('knowledge-document-row').filter({ hasText: 'otters.pdf' });
	await expect(row).toBeVisible();
	// The status chip follows the ingestion live (knowledge.document events) until the document is ready.
	await expect(row.getByTestId('knowledge-status')).toHaveAttribute('data-status', 'Ready', {
		timeout: 60_000
	});
	await expect(row).toContainText('Otter Field Guide');
	await page.screenshot({ path: info.outputPath('knowledge-documents.png') });

	await row.getByRole('button', { name: 'Document actions' }).click();
	await page.getByRole('menuitem', { name: 'View chunks' }).click();
	await expect(page.getByTestId('chunks-dialog')).toContainText('stones as tools');
	await page.keyboard.press('Escape');

	await page.getByRole('link', { name: 'Search' }).click();
	await page.getByLabel('Query').fill('Which otters use stones as tools?');
	await page.getByRole('button', { name: 'Search', exact: true }).click();
	const hit = page.getByTestId('knowledge-search-hit').first();
	await expect(hit).toContainText('Otter Field Guide');
	await expect(hit.locator('mark').first()).toBeVisible();
	await page.screenshot({ path: info.outputPath('knowledge-search.png') });

	await page.getByRole('link', { name: 'Graph' }).click();
	await expect(page.getByTestId('knowledge-graph')).toContainText('Graph extraction is off');

	// Attach the base to an agent with auto-retrieval (agent editor → Knowledge).
	const agent = await scriptedAgent(page.request, 'Otter expert', 'slow');
	await page.goto(`/agents/${agent.id}/settings/knowledge`);
	const section = page.getByTestId('section-knowledge');
	await section.getByRole('checkbox', { name: 'Field guides' }).check();
	await section.getByRole('checkbox', { name: /Retrieve automatically/ }).check();
	await expect(section.getByLabel('Passages per message')).toBeVisible();
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();

	await page.goto('/knowledge');
	const card = page.getByTestId('knowledge-base-card').filter({ hasText: 'Field guides' });
	await expect(card).toContainText('1 document(s)');
	await expect(card).toContainText('Used by Otter expert');
});

test('graph explorer shows extracted entities and their details', async ({ page }, info) => {
	await signIn(page, '/knowledge');
	const connectionId = await fakeConnection(page.request);
	const headers = { 'X-Otomo-Client': 'web' };
	const created = await page.request.post('/api/knowledge-bases', {
		headers,
		data: {
			name: 'Otter graph',
			embeddingModel: { connectionId, modelId: 'embed' },
			graphExtraction: {
				enabled: true,
				model: { connectionId, modelId: 'graph-extract' },
				entityTypes: ['Concept', 'Location']
			}
		}
	});
	expect(created.status()).toBe(201);
	const kb = (await created.json()) as { id: string };
	const added = await page.request.post(`/api/knowledge-bases/${kb.id}/documents/text`, {
		headers,
		data: {
			title: 'Otters',
			markdown: '# Otters\n\nSea otters live in the North Pacific. Kelp forests shelter them.'
		}
	});
	expect(added.status()).toBe(202);

	await page.goto(`/knowledge/${kb.id}`);
	await expect(
		page.getByTestId('knowledge-document-row').getByTestId('knowledge-status')
	).toHaveAttribute('data-status', 'Ready', { timeout: 60_000 });

	await page.getByRole('link', { name: 'Graph' }).click();
	const graph = page.getByTestId('knowledge-graph');
	await expect(graph.getByTestId('knowledge-graph-canvas').locator('canvas').first()).toBeVisible();
	await expect(graph).not.toContainText('No entities yet.');
	await page.screenshot({ path: info.outputPath('knowledge-graph.png') });

	// One entity alone is laid out in the middle of the canvas: click it to open its details.
	await graph.getByLabel('Entity').fill('North Pacific');
	await graph.getByLabel('Depth').selectOption('0');
	await graph.getByRole('button', { name: 'Show' }).click();
	await page.waitForTimeout(300);
	await graph.getByTestId('knowledge-graph-canvas').click();
	const entity = page.getByTestId('knowledge-entity');
	await expect(entity).toContainText('North Pacific Ocean');
	await expect(entity).toContainText('Location');
	await expect(entity).toContainText('LIVES_IN');
	await expect(entity).toContainText('Sea otter');
	await expect(entity).toContainText('Kelp forests shelter them.');
	await page.screenshot({ path: info.outputPath('knowledge-entity.png') });
});
