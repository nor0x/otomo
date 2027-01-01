import { describe, expect, it } from 'vitest';
import {
	apiKeyOptional,
	capabilities,
	connectionStatus,
	formatPrice,
	formatTokens,
	groupModels,
	hasCapability,
	mistralBaseUrl,
	mistralRegionOf,
	providerKinds,
	requiresBaseUrl,
	sameModel,
	type ModelInfo,
	type ProviderConnection
} from './providers.ts';

function totals() {
	return {
		from: '2026-12-20T00:00:00Z',
		inputTokens: 0,
		outputTokens: 0,
		cachedInputTokens: 0,
		costUsd: 0,
		calls: 0,
		valueUsd: 0
	};
}

function connection(overrides: Partial<ProviderConnection> = {}): ProviderConnection {
	return {
		id: 'c1',
		name: 'OpenAI',
		kind: 'OpenAI',
		baseUrl: null,
		hasApiKey: true,
		apiKeyHint: 'sk-…abcd',
		extraHeaderNames: [],
		enabled: true,
		lastTestedAt: null,
		lastTestError: null,
		modelCount: 0,
		usage: { today: totals(), last7Days: totals(), last30Days: totals() },
		balance: null,
		...overrides
	};
}

function model(overrides: Partial<ModelInfo> = {}): ModelInfo {
	return {
		connectionId: 'c1',
		modelId: 'gpt-x',
		displayName: 'GPT X',
		contextWindow: 128000,
		maxOutputTokens: 16000,
		supportsTools: true,
		supportsVision: false,
		supportsReasoning: false,
		isEmbedding: false,
		embeddingDimensions: null,
		inputPricePerMTokUsd: 1,
		outputPricePerMTokUsd: 4,
		cachedInputPricePerMTokUsd: null,
		source: 'Discovered',
		hidden: false,
		fetchedAt: '2026-12-01T00:00:00Z',
		...overrides
	};
}

describe('provider kinds', () => {
	it('requires a base URL only for self-hosted kinds', () => {
		expect(requiresBaseUrl('OpenAICompatible')).toBe(true);
		expect(requiresBaseUrl('Ollama')).toBe(true);
		expect(requiresBaseUrl('OpenAI')).toBe(false);
		expect(requiresBaseUrl('Anthropic')).toBe(false);
	});

	it('makes the API key optional for local servers', () => {
		expect(apiKeyOptional('Ollama')).toBe(true);
		expect(apiKeyOptional('OpenAICompatible')).toBe(true);
		expect(apiKeyOptional('OpenRouter')).toBe(false);
	});
});

describe('Mistral regions', () => {
	it('reads the region from a stored base URL', () => {
		expect(mistralRegionOf(null)).toBe('global');
		expect(mistralRegionOf('')).toBe('global');
		expect(mistralRegionOf('https://api.mistral.ai/v1/')).toBe('global');
		expect(mistralRegionOf('https://api.eu.mistral.ai/v1')).toBe('eu');
		expect(mistralRegionOf('https://api.us.mistral.ai/v1/')).toBe('us');
		expect(mistralRegionOf('https://llm-proxy.example.com/v1')).toBe('custom');
	});

	it('turns a region into the base URL to send', () => {
		expect(mistralBaseUrl('global', 'https://ignored.example.com')).toBe('');
		expect(mistralBaseUrl('eu', '')).toBe('https://api.eu.mistral.ai/v1');
		expect(mistralBaseUrl('us', '')).toBe('https://api.us.mistral.ai/v1');
		expect(mistralBaseUrl('custom', ' https://llm-proxy.example.com/v1 ')).toBe(
			'https://llm-proxy.example.com/v1'
		);
	});

	it('needs no base URL and offers Mistral as a kind', () => {
		expect(requiresBaseUrl('Mistral')).toBe(false);
		expect(apiKeyOptional('Mistral')).toBe(false);
		expect(providerKinds).toContain('Mistral');
	});
});

describe('connectionStatus', () => {
	it('is untested, ok or error from the last test', () => {
		expect(connectionStatus(connection())).toBe('untested');
		expect(connectionStatus(connection({ lastTestedAt: '2026-12-01T00:00:00Z' }))).toBe('ok');
		expect(
			connectionStatus(
				connection({ lastTestedAt: '2026-12-01T00:00:00Z', lastTestError: 'Invalid API key' })
			)
		).toBe('error');
	});
});

describe('formatting', () => {
	it('formats prices per million tokens', () => {
		expect(formatPrice(3)).toBe('$3.00');
		expect(formatPrice(0.075)).toBe('$0.075');
		expect(formatPrice(0)).toBe('free');
		expect(formatPrice(null)).toBe('');
	});

	it('formats token counts', () => {
		expect(formatTokens(200000)).toBe('200k');
		expect(formatTokens(1000000)).toBe('1M');
		expect(formatTokens(1048576)).toBe('1M');
		expect(formatTokens(2500000)).toBe('2.5M');
		expect(formatTokens(512)).toBe('512');
		expect(formatTokens(null)).toBe('');
	});
});

describe('capabilities', () => {
	it('lists chat capabilities and treats embedding models separately', () => {
		expect(capabilities(model({ supportsVision: true, supportsReasoning: true }))).toEqual([
			'tools',
			'vision',
			'reasoning'
		]);
		expect(capabilities(model({ isEmbedding: true, supportsTools: true }))).toEqual(['embedding']);
	});

	it('matches chat models when no capability is required', () => {
		expect(hasCapability(model(), undefined)).toBe(true);
		expect(hasCapability(model({ isEmbedding: true }), undefined)).toBe(false);
		expect(hasCapability(model({ isEmbedding: true }), 'embedding')).toBe(true);
		expect(hasCapability(model(), 'vision')).toBe(false);
	});
});

describe('groupModels', () => {
	const connections = [
		connection({ id: 'c1', name: 'OpenAI' }),
		connection({ id: 'c2', name: 'Local', kind: 'Ollama' }),
		connection({ id: 'c3', name: 'Off', enabled: false })
	];
	const models = [
		model({ connectionId: 'c1', modelId: 'gpt-b', displayName: 'B model' }),
		model({ connectionId: 'c1', modelId: 'gpt-a', displayName: 'A model', supportsVision: true }),
		model({ connectionId: 'c1', modelId: 'old', displayName: 'Old', hidden: true }),
		model({ connectionId: 'c1', modelId: 'embed', displayName: 'Embed', isEmbedding: true }),
		model({ connectionId: 'c2', modelId: 'llama', displayName: 'Llama' }),
		model({ connectionId: 'c3', modelId: 'disabled', displayName: 'Disabled' })
	];

	it('groups visible chat models of enabled connections, sorted by name', () => {
		const groups = groupModels(models, connections);
		expect(groups.map((g) => g.connection.id)).toEqual(['c1', 'c2']);
		expect(groups[0].models.map((m) => m.modelId)).toEqual(['gpt-a', 'gpt-b']);
	});

	it('filters by capability and drops empty groups', () => {
		expect(groupModels(models, connections, 'embedding')).toMatchObject([
			{ connection: { id: 'c1' }, models: [{ modelId: 'embed' }] }
		]);
		expect(groupModels(models, connections, 'vision')[0].models.map((m) => m.modelId)).toEqual([
			'gpt-a'
		]);
	});

	it('searches ID and display name case-insensitively', () => {
		expect(
			groupModels(models, connections, undefined, 'LLA').flatMap((g) =>
				g.models.map((m) => m.modelId)
			)
		).toEqual(['llama']);
		expect(
			groupModels(models, connections, undefined, 'gpt-b').flatMap((g) =>
				g.models.map((m) => m.modelId)
			)
		).toEqual(['gpt-b']);
	});
});

describe('sameModel', () => {
	it('compares connection and model ID', () => {
		const a = { connectionId: 'c1', modelId: 'm' };
		expect(sameModel(a, { connectionId: 'c1', modelId: 'm' })).toBe(true);
		expect(sameModel(a, { connectionId: 'c2', modelId: 'm' })).toBe(false);
		expect(sameModel(a, null)).toBe(false);
	});
});
