import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// Model providers and the model catalog (spec 04 §5.3, §7).

export type ProviderConnection = Schemas['ProviderConnectionDto'];
export type ProviderKind = Schemas['ProviderKind'];
export type ProviderRequest = Schemas['ProviderConnectionRequest'];
export type ProviderTestResult = Schemas['ProviderTestResult'];
export type ModelInfo = Schemas['ModelInfoDto'];
export type ModelOverride = Schemas['ModelOverrideRequest'];
export type ModelCapability = 'tools' | 'vision' | 'reasoning' | 'embedding';
export interface ModelRef {
	connectionId: string;
	modelId: string;
}

/** The kinds a user can add; `Fake` exists only on test servers. */
export const providerKinds: ProviderKind[] = [
	'OpenAI',
	'Anthropic',
	'OpenRouter',
	'Mistral',
	'OpenAICompatible',
	'Ollama'
];

export const queryKeys = {
	providers: ['providers'] as const,
	models: (connectionId?: string, includeHidden = false) =>
		['models', connectionId ?? 'all', includeHidden] as const
};

/** Kinds that only work with a base URL. */
export function requiresBaseUrl(kind: ProviderKind): boolean {
	return kind === 'OpenAICompatible' || kind === 'Ollama';
}

/** Kinds whose API key is optional (local servers). */
export function apiKeyOptional(kind: ProviderKind): boolean {
	return kind === 'OpenAICompatible' || kind === 'Ollama' || kind === 'Fake';
}

export function defaultBaseUrl(kind: ProviderKind): string {
	switch (kind) {
		case 'Ollama':
			return 'http://localhost:11434';
		case 'OpenAICompatible':
			return 'http://localhost:1234/v1';
		default:
			return '';
	}
}

/** Where a Mistral connection sends its calls (spec 33 §7); `global` is an empty base URL. */
export type MistralRegion = 'global' | 'eu' | 'us' | 'custom';

export const mistralRegions: MistralRegion[] = ['global', 'eu', 'us', 'custom'];

const mistralRegionUrls: Record<'eu' | 'us', string> = {
	eu: 'https://api.eu.mistral.ai/v1',
	us: 'https://api.us.mistral.ai/v1'
};

/** The region a stored base URL stands for. */
export function mistralRegionOf(baseUrl: string | null | undefined): MistralRegion {
	const url = (baseUrl ?? '').trim().replace(/\/+$/, '');
	if (!url || url === 'https://api.mistral.ai/v1') return 'global';
	if (url === mistralRegionUrls.eu) return 'eu';
	if (url === mistralRegionUrls.us) return 'us';
	return 'custom';
}

/** The base URL to send for a region; `custom` uses the URL the user typed. */
export function mistralBaseUrl(region: MistralRegion, customUrl: string): string {
	if (region === 'eu' || region === 'us') return mistralRegionUrls[region];
	return region === 'custom' ? customUrl.trim() : '';
}

export type ConnectionStatus = 'ok' | 'error' | 'untested';

export function connectionStatus(connection: ProviderConnection): ConnectionStatus {
	if (connection.lastTestError) return 'error';
	return connection.lastTestedAt ? 'ok' : 'untested';
}

/** `$3.00` per million tokens; `free` for 0; empty when unknown. */
export function formatPrice(usdPerMTok: number | string | null | undefined): string {
	if (usdPerMTok === null || usdPerMTok === undefined || usdPerMTok === '') return '';
	const value = Number(usdPerMTok);
	if (value === 0) return 'free';
	return `$${value < 0.1 ? value.toPrecision(2) : value.toFixed(2)}`;
}

/** `200k`, `1M`, `131k`; empty when unknown. */
export function formatTokens(tokens: number | string | null | undefined): string {
	if (tokens === null || tokens === undefined || tokens === '') return '';
	const value = Number(tokens);
	if (value >= 1_000_000) return `${Number((value / 1_000_000).toFixed(1))}M`;
	if (value >= 1000) return `${Math.round(value / 1000)}k`;
	return String(value);
}

export function capabilities(model: ModelInfo): ModelCapability[] {
	const result: ModelCapability[] = [];
	if (model.isEmbedding) return ['embedding'];
	if (model.supportsTools) result.push('tools');
	if (model.supportsVision) result.push('vision');
	if (model.supportsReasoning) result.push('reasoning');
	return result;
}

export function hasCapability(model: ModelInfo, capability: ModelCapability | undefined): boolean {
	if (!capability) return !model.isEmbedding;
	return capabilities(model).includes(capability);
}

export interface ModelGroup {
	connection: ProviderConnection;
	models: ModelInfo[];
}

/**
 * Groups models by connection for the model picker: enabled connections only, filtered by the required
 * capability (chat models when none) and a case-insensitive search over ID and name.
 */
export function groupModels(
	models: ModelInfo[],
	connections: ProviderConnection[],
	capability?: ModelCapability,
	search = ''
): ModelGroup[] {
	const needle = search.trim().toLowerCase();
	return connections
		.filter((c) => c.enabled)
		.map((connection) => ({
			connection,
			models: models
				.filter((m) => m.connectionId === connection.id && !m.hidden)
				.filter((m) => hasCapability(m, capability))
				.filter(
					(m) =>
						!needle ||
						m.modelId.toLowerCase().includes(needle) ||
						m.displayName.toLowerCase().includes(needle)
				)
				.sort((a, b) => a.displayName.localeCompare(b.displayName))
		}))
		.filter((group) => group.models.length > 0);
}

export function sameModel(a: ModelRef | null | undefined, b: ModelRef | null | undefined): boolean {
	return !!a && !!b && a.connectionId === b.connectionId && a.modelId === b.modelId;
}

// API calls

export function listProviders(): Promise<ProviderConnection[]> {
	return unwrap(api.GET('/api/providers'));
}

/** The connection and its ETag, for an update with If-Match. */
export async function getProvider(
	id: string
): Promise<{ connection: ProviderConnection; etag: string }> {
	const result = await api.GET('/api/providers/{id}', { params: { path: { id } } });
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { connection: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

export function createProvider(body: ProviderRequest): Promise<ProviderConnection> {
	return unwrap(api.POST('/api/providers', { body }));
}

export function updateProvider(
	id: string,
	etag: string,
	body: ProviderRequest
): Promise<ProviderConnection> {
	return unwrap(
		api.PUT('/api/providers/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

export function deleteProvider(id: string): Promise<unknown> {
	return unwrap(api.DELETE('/api/providers/{id}', { params: { path: { id } } }));
}

export function testProvider(id: string, modelId?: string): Promise<ProviderTestResult> {
	return unwrap(
		api.POST('/api/providers/{id}/test', {
			params: { path: { id } },
			body: { modelId: modelId || null }
		})
	);
}

export function refreshModels(id: string): Promise<Schemas['RefreshResult']> {
	return unwrap(api.POST('/api/providers/{id}/refresh-models', { params: { path: { id } } }));
}

export function listModels(query: {
	connectionId?: string;
	capability?: ModelCapability;
	includeHidden?: boolean;
}): Promise<ModelInfo[]> {
	return unwrap(api.GET('/api/models', { params: { query } }));
}

export function updateModel(
	connectionId: string,
	modelId: string,
	body: ModelOverride
): Promise<ModelInfo> {
	return unwrap(
		api.PUT('/api/models/{connectionId}/{modelId}', {
			params: { path: { connectionId, modelId } },
			body
		})
	);
}
