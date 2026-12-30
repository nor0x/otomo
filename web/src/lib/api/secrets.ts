import { api, unwrap, type Schemas } from './client.ts';
import { ApiError, toApiError } from './errors.ts';

// Secrets (spec 20 §5, ST-07): metadata and where each is used. Values are write-only: they go in with create and
// rotate, and no response ever carries one.

export type SecretDto = Schemas['SecretDto'];
export type SecretUsage = Schemas['SecretUsageDto'];
export type SecretKind = Schemas['SecretKind'];
export type SecretCreateRequest = Schemas['SecretCreateRequest'];
export type SecretUpdateRequest = Schemas['SecretUpdateRequest'];

export const secretKinds: SecretKind[] = ['ApiKey', 'Token', 'Password', 'OAuthToken', 'Generic'];

export const secretQueryKeys = { all: ['secrets'] as const };

export interface SecretWithEtag {
	secret: SecretDto;
	etag: string;
}

/** 409 `secret_in_use`: the secret is still referenced, by `usedBy`. */
export class SecretInUseError extends ApiError {
	readonly usedBy: SecretUsage[];

	constructor(error: ApiError, usedBy: SecretUsage[]) {
		super({
			status: error.status,
			errorCode: error.errorCode,
			title: error.title,
			detail: error.detail
		});
		this.usedBy = usedBy;
	}
}

function withEtag(result: { data?: unknown; error?: unknown; response: Response }): SecretWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { secret: result.data as SecretDto, etag: result.response.headers.get('ETag') ?? '' };
}

export function listSecrets(): Promise<SecretDto[]> {
	return unwrap(api.GET('/api/secrets'));
}

export async function getSecret(id: string): Promise<SecretWithEtag> {
	return withEtag(await api.GET('/api/secrets/{id}', { params: { path: { id } } }));
}

export async function createSecret(body: SecretCreateRequest): Promise<SecretWithEtag> {
	return withEtag(await api.POST('/api/secrets', { body }));
}

export async function updateSecret(
	id: string,
	etag: string,
	body: SecretUpdateRequest
): Promise<SecretWithEtag> {
	return withEtag(
		await api.PUT('/api/secrets/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

/** Throws {@link SecretInUseError} while the secret is used somewhere. */
export async function deleteSecret(id: string, etag: string): Promise<void> {
	const result = await api.DELETE('/api/secrets/{id}', {
		params: { path: { id } },
		headers: { 'If-Match': etag }
	});
	if (result.response.ok) return;
	const error = toApiError(result.response.status, result.error, result.response.statusText);
	const body = result.error as { usedBy?: unknown } | undefined;
	if (error.errorCode === 'secret_in_use' && Array.isArray(body?.usedBy)) {
		throw new SecretInUseError(error, body.usedBy as SecretUsage[]);
	}
	throw error;
}

/** Where the settings for a usage live, for the "used by" chips. */
export function usageHref(usage: SecretUsage): string {
	switch (usage.kind) {
		case 'providerConnection':
			return '/settings/providers';
		case 'mcpServer':
			return '/settings/mcp';
		case 'sandboxTemplate':
			return '/settings/sandbox-templates';
		case 'notificationChannel':
			return '/settings/notifications';
		case 'agent':
			// The section with the reference: a secret variable (spec 32 §7) or the external CLI's API key.
			return `/agents/${usage.id}/settings${usage.section ? `/${usage.section}` : ''}`;
		default:
			return '/settings';
	}
}
