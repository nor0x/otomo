import { api, unwrap, type Schemas } from './client.ts';

// The signed-in user and pairing (spec 03 §5.4, §5.6), as the desktop's Settings → This device uses them (spec 21 NA-11).

export type Me = Schemas['MeDto'];
export type Pairing = Schemas['PairingDto'];

export function getMe(): Promise<Me> {
	return unwrap(api.GET('/api/me'));
}

/** Sets the owner's first password: the embedded owner has none and needs no current one (spec 03 §5.4). */
export async function setFirstPassword(newPassword: string): Promise<void> {
	await unwrap(api.PUT('/api/me/password', { body: { currentPassword: null, newPassword } }));
}

/** A single-use pairing code for 5 minutes and its `otomo://pair` link (spec 03 §5.6). */
export function startPairing(): Promise<Pairing> {
	return unwrap(api.POST('/api/devices/pairing'));
}
