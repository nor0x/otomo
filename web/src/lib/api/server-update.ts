import { api, unwrap, type Schemas } from './client.ts';

// The server update notice (spec 25 §5.2, §6.2, D69): newer otomo releases, for the owner of a server in server mode.

export type ServerUpdateStatus =
	'disabled' | 'managedByApp' | 'notChecked' | 'upToDate' | 'available' | 'failed';
export type ServerDeployment = 'container' | 'binary' | 'embedded';
export type ServerUpdate = Omit<Schemas['ServerUpdateDto'], 'status' | 'deployment'> & {
	status: ServerUpdateStatus;
	deployment: ServerDeployment;
};

export const serverUpdateQueryKey = ['server-update'] as const;

/** How often the shell asks again (the server itself checks every 6 hours). */
export const serverUpdateRefetchMs = 60 * 60 * 1000;

export async function getServerUpdate(): Promise<ServerUpdate> {
	return (await unwrap(api.GET('/api/server-update'))) as ServerUpdate;
}

export async function checkServerUpdate(): Promise<ServerUpdate> {
	return (await unwrap(api.POST('/api/server-update/check'))) as ServerUpdate;
}

/** The version whose banner the user dismissed with "Later" (spec 25 §4). */
export const dismissedKey = 'otomo.serverUpdate.dismissed';

export function dismissedVersion(
	storage: Pick<Storage, 'getItem'> | null = safeStorage()
): string | null {
	try {
		return storage?.getItem(dismissedKey) ?? null;
	} catch {
		return null;
	}
}

export function dismissVersion(
	version: string,
	storage: Pick<Storage, 'setItem'> | null = safeStorage()
): void {
	try {
		storage?.setItem(dismissedKey, version);
	} catch {
		// Private mode or a full store: the banner comes back on the next load, which is acceptable.
	}
}

/** Whether the shell shows the banner: an update this user has not put off with "Later". */
export function bannerShown(state: ServerUpdate | undefined, dismissed: string | null): boolean {
	return (
		state?.status === 'available' && !!state.latestVersion && state.latestVersion !== dismissed
	);
}

function safeStorage(): Storage | null {
	try {
		return typeof localStorage === 'undefined' ? null : localStorage;
	} catch {
		return null;
	}
}
