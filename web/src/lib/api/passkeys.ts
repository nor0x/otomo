import { api, unwrap, type Schemas } from './client.ts';
import type {
	NativeBridge,
	PasskeyCredentialJson,
	PasskeyOptionsJson
} from '#lib/native/bridge.ts';

// Passkeys (spec 03 API-11, D57): the owner's passkeys for signing in to this server from a browser. The server keeps
// the public keys; responses carry an ID, a name and dates, never key material.

export type Passkey = Schemas['PasskeyDto'];

export const passkeyQueryKeys = { all: ['passkeys'] as const };

export function listPasskeys(): Promise<Passkey[]> {
	return unwrap(api.GET('/api/auth/passkeys'));
}

/**
 * The options for making a passkey (`navigator.credentials.create`); the server keeps the ceremony's state in a cookie.
 * Throws `reauthentication_required` (an {@link ApiError}) without a fresh authentication (D35).
 */
export async function passkeyCreationOptions(): Promise<PasskeyOptionsJson> {
	return (await unwrap(api.POST('/api/auth/passkey/register/options'))) as PasskeyOptionsJson;
}

/** Adds the passkey the browser made, with `name` (the server picks one when it is empty). */
export function registerPasskey(credential: PasskeyCredentialJson, name: string): Promise<Passkey> {
	return unwrap(
		api.POST('/api/auth/passkey/register', { body: { credential, name: name.trim() || null } })
	);
}

/** Signs in with a passkey; false when the user cancelled, an {@link ApiError} when the server refused it. */
export async function signInWithPasskey(
	bridge: Pick<NativeBridge, 'getPasskey'>,
	rememberMe: boolean
): Promise<boolean> {
	const options = await unwrap(api.POST('/api/auth/passkey/login/options'));
	const credential = await bridge.getPasskey(options as PasskeyOptionsJson);
	if (!credential) return false;
	await unwrap(api.POST('/api/auth/passkey/login', { body: { credential, rememberMe } }));
	return true;
}

export function renamePasskey(id: string, name: string): Promise<Passkey> {
	return unwrap(api.PATCH('/api/auth/passkeys/{id}', { params: { path: { id } }, body: { name } }));
}

/** Throws `reauthentication_required` without a fresh authentication (D35). */
export async function removePasskey(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/auth/passkeys/{id}', { params: { path: { id } } }));
}
