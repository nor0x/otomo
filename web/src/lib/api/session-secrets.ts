import { api, unwrap, type Schemas } from './client.ts';

/** A session secret of a thread (spec 30): names, expiry and hosts only, never the value. */
export type SessionSecret = Schemas['SessionSecretDto'];

/** `sessionSecret.provided` / `.forgotten` / `.expired` on the thread's topic. */
export const sessionSecretEvents = [
	'sessionSecret.provided',
	'sessionSecret.forgotten',
	'sessionSecret.expired'
] as const;

export const sessionSecretQueryKeys = {
	thread: (threadId: string) => ['session-secrets', threadId] as const
};

/** Values shorter than this are used but can't be hidden reliably in output (spec 30 §6.6, `MinRedactableLength`). */
export const minRedactableLength = 8;

export function listSessionSecrets(threadId: string): Promise<SessionSecret[]> {
	return unwrap(
		api.GET('/api/threads/{threadId}/session-secrets', { params: { path: { threadId } } })
	);
}

export async function forgetSessionSecret(
	threadId: string,
	agentId: string,
	name: string
): Promise<void> {
	await unwrap(
		api.DELETE('/api/threads/{threadId}/session-secrets/{agentId}/{name}', {
			params: { path: { threadId, agentId, name } }
		})
	);
}

/**
 * Answers a secret request. The value goes only into this request's body; nothing keeps it, unless `keepForAgent`
 * stores it as a secret variable of the agent (spec 32 §6.7).
 */
export async function provideSecret(
	id: string,
	value: string,
	ttlMinutes?: number,
	keepForAgent = false
): Promise<void> {
	await unwrap(
		api.POST('/api/input-requests/{id}/secret', {
			params: { path: { id } },
			body: { value, ttlMinutes: ttlMinutes ?? null, keepForAgent }
		})
	);
}
