import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { ModelInfo, ProviderConnection } from '#lib/api/providers.ts';
import Host from './model-picker-host.test.svelte';

const connections = [
	{ id: 'c1', name: 'Cloud', kind: 'OpenAI', enabled: true },
	{ id: 'c2', name: 'Local', kind: 'Ollama', enabled: true }
] as ProviderConnection[];

function model(connectionId: string, modelId: string, extra: Partial<ModelInfo> = {}): ModelInfo {
	return {
		connectionId,
		modelId,
		displayName: modelId,
		contextWindow: 128000,
		supportsTools: true,
		supportsVision: false,
		supportsReasoning: false,
		isEmbedding: false,
		inputPricePerMTokUsd: 1,
		outputPricePerMTokUsd: 4,
		hidden: false,
		...extra
	} as ModelInfo;
}

const models = [
	model('c1', 'gpt-big', { supportsVision: true }),
	model('c1', 'text-embed', { isEmbedding: true }),
	model('c2', 'llama', { inputPricePerMTokUsd: 0, outputPricePerMTokUsd: 0 })
];

describe('model picker', () => {
	it('groups chat models by connection and binds the selection', async () => {
		await render(Host, { models, connections });

		await page.getByTestId('model-picker').click();
		await expect.element(page.getByRole('group', { name: 'Cloud' })).toBeVisible();
		await expect.element(page.getByRole('group', { name: 'Local' })).toBeVisible();
		await expect.element(page.getByRole('option', { name: /text-embed/ })).not.toBeInTheDocument();

		await page.getByRole('option', { name: /llama/ }).click();
		await expect.element(page.getByTestId('picked')).toHaveTextContent('c2/llama');
		await expect.element(page.getByTestId('model-picker')).toHaveTextContent('llama · Local');
	});

	it('searches and filters by capability', async () => {
		await render(Host, { models, connections, capability: 'embedding' });

		await page.getByTestId('model-picker').click();
		await expect.element(page.getByRole('option', { name: /text-embed/ })).toBeVisible();
		await expect.element(page.getByRole('option', { name: /gpt-big/ })).not.toBeInTheDocument();

		await page.getByRole('searchbox').fill('nothing');
		await expect.element(page.getByText('No matching models')).toBeVisible();
	});
});
