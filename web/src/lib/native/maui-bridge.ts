import type { NativeBridge, Platform } from './bridge.ts';

/** What the native host injects as `window.__OTOMO_NATIVE__` before the SPA starts (spec 21). */
export interface NativeHost {
	platform: Exclude<Platform, 'web'>;
	invoke(method: string, args?: unknown): Promise<unknown>;
	onDeepLink?(handler: (route: string) => void): () => void;
}

/** {@link NativeBridge} that forwards every call to the MAUI host (spec 21 §5.3). */
export function createMauiBridge(host: NativeHost): NativeBridge {
	const call = <T>(method: string, args?: unknown) => host.invoke(method, args) as Promise<T>;
	return {
		platform: host.platform,
		isNative: true,
		getConnection: () => call('getConnection'),
		listProfiles: () => call('listProfiles'),
		addProfileByPairing: (url, code, name) => call('addProfileByPairing', { url, code, name }),
		switchProfile: (profileId) => call('switchProfile', { profileId }),
		removeProfile: (profileId) => call('removeProfile', { profileId }),
		scanQrCode: () => call('scanQrCode'),
		notify: (n) => call('notify', n),
		setBadgeCount: (count) => call('setBadgeCount', { count }),
		// The app shows local notifications while connected; remote native push is later work (spec 15 §11).
		pushState: () => Promise.resolve('unsupported'),
		subscribePush: () => Promise.resolve(null),
		unsubscribePush: () => Promise.resolve(null),
		pickAndUploadFiles: (opts) => call('pickAndUploadFiles', opts),
		share: (data) => call('share', data),
		openExternal: (url) => call('openExternal', { url }),
		onDeepLink: (handler) => host.onDeepLink?.(handler) ?? (() => {})
	};
}
