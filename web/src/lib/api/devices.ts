import { api, unwrap, type Schemas } from './client.ts';

// The signed-in user, devices and pairing (spec 03 §5.4, §5.6): Settings → Devices & pairing (API-13) and the
// desktop's Settings → This device (spec 21 NA-11).

export type Me = Schemas['MeDto'];
export type Pairing = Schemas['PairingDto'];
export type Device = Schemas['DeviceDto'];
export type DevicePage = Schemas['CursorPageOfDeviceDto'];

export const deviceQueryKeys = {
	all: ['devices'] as const,
	list: (revoked: boolean) => ['devices', { revoked }] as const
};

export function getMe(): Promise<Me> {
	return unwrap(api.GET('/api/me'));
}

/** Sets the owner's first password: the embedded owner has none and needs no current one (spec 03 §5.4). */
export async function setFirstPassword(newPassword: string): Promise<void> {
	await unwrap(api.PUT('/api/me/password', { body: { currentPassword: null, newPassword } }));
}

/**
 * A single-use pairing code for 5 minutes and its `otomo://pair` link (spec 03 §5.6). Throws `ApiError`
 * `reauthentication_required` unless the password was confirmed in the last 10 minutes (D35, D56).
 */
export function startPairing(): Promise<Pairing> {
	return unwrap(api.POST('/api/devices/pairing'));
}

/** One page of the user's active (`revoked: false`) or revoked devices, newest first. */
export function listDevices(revoked: boolean, cursor?: string): Promise<DevicePage> {
	return unwrap(api.GET('/api/devices', { params: { query: { revoked, cursor, limit: 50 } } }));
}

/** Revokes a device: its token stops working at once. Revoking a revoked device changes nothing. */
export async function revokeDevice(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/devices/{id}', { params: { path: { id } } }));
}
