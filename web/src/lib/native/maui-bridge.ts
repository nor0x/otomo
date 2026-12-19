import {
	NativeBridgeError,
	type AppLockSetting,
	type AppUpdateState,
	type DesktopSettingsState,
	nativeBridgeErrorCodes,
	type Connection,
	type FileDto,
	type NativeBridge,
	type NativeBridgeErrorCode,
	type Platform,
	type ServerProfile
} from './bridge.ts';

/** The methods the native app answers (spec 21 §5.3); the others of {@link NativeBridge} stay here. */
export type NativeMethod =
	| 'getConnection'
	| 'listProfiles'
	| 'addProfileByPairing'
	| 'switchProfile'
	| 'removeProfile'
	| 'scanQrCode'
	| 'notify'
	| 'setBadgeCount'
	| 'setThemeColor'
	| 'pickAndUploadFiles'
	| 'share'
	| 'openExternal'
	| 'getAppLock'
	| 'setAppLock'
	| 'getDesktopSettings'
	| 'setDesktopSettings'
	| 'getAppUpdate'
	| 'checkForAppUpdate'
	| 'setAppUpdateAutomatic'
	| 'applyAppUpdate';

/** What the native host injects as `window.__OTOMO_NATIVE__` before the SPA starts (spec 21 §9.1). */
export interface NativeHost {
	platform: Exclude<Platform, 'web'>;
	/** The app's version. */
	version?: string;
	/**
	 * Calls the native side with an arguments object (or nothing); resolves with its result, or
	 * rejects with an `Error` named `NativeBridgeError` that carries `code`.
	 */
	invoke(method: NativeMethod, args?: object): Promise<unknown>;
	onDeepLink?(handler: (route: string) => void): () => void;
	/** Since NA-09; a host without it never reports a return from the background. */
	onResume?(handler: (info: { backgroundMs: number }) => void): () => void;
}

function isCode(code: unknown): code is NativeBridgeErrorCode {
	return (nativeBridgeErrorCodes as readonly unknown[]).includes(code);
}

/** The host's rejection as a {@link NativeBridgeError}; an unknown code becomes `internal_error`. */
export function toNativeBridgeError(error: unknown): NativeBridgeError {
	if (error instanceof NativeBridgeError) return error;
	const code = (error as { code?: unknown } | null)?.code;
	const message =
		error instanceof Error && error.message ? error.message : 'The native call failed.';
	return new NativeBridgeError(isCode(code) ? code : 'internal_error', message);
}

/**
 * {@link NativeBridge} that forwards calls to the MAUI host (spec 21 §5.3). Arguments go as one
 * object with exactly the fields the native side reads; absent optional fields are `null`.
 */
export function createMauiBridge(host: NativeHost): NativeBridge {
	async function call<T>(method: NativeMethod, args?: object): Promise<T> {
		try {
			return (await host.invoke(method, args)) as T;
		} catch (error) {
			throw toNativeBridgeError(error);
		}
	}
	const done = async (method: NativeMethod, args: object) => {
		await call<null>(method, args);
	};

	return {
		platform: host.platform,
		isNative: true,
		getConnection: () => call<Connection>('getConnection'),
		listProfiles: () => call<ServerProfile[]>('listProfiles'),
		addProfileByPairing: (url, code, name, options) =>
			call<ServerProfile>('addProfileByPairing', {
				url,
				code,
				name,
				allowPrivateHttp: options?.allowPrivateHttp ?? false
			}),
		switchProfile: (profileId) => done('switchProfile', { profileId }),
		removeProfile: (profileId) => done('removeProfile', { profileId }),
		scanQrCode: async () => (await call<string | null>('scanQrCode')) ?? null,
		notify: ({ title, body, route }) => done('notify', { title, body, route: route ?? null }),
		setBadgeCount: (count) => done('setBadgeCount', { count }),
		setThemeColor: ({ color, dark }) => done('setThemeColor', { color, dark }),
		// The app shows local notifications while connected; remote native push is later work (spec 15 §11).
		pushState: () => Promise.resolve('unsupported'),
		subscribePush: () => Promise.resolve(null),
		unsubscribePush: () => Promise.resolve(null),
		pickAndUploadFiles: ({ multiple, accept }) =>
			call<FileDto[]>('pickAndUploadFiles', { multiple, accept: accept ?? null }),
		share: ({ title, text, url, fileId }) =>
			done('share', {
				title: title ?? null,
				text: text ?? null,
				url: url ?? null,
				fileId: fileId ?? null
			}),
		openExternal: (url) => done('openExternal', { url }),
		onDeepLink: (handler) => host.onDeepLink?.(handler) ?? (() => {}),
		getAppLock: () => call<AppLockSetting>('getAppLock'),
		setAppLock: (enabled) => done('setAppLock', { enabled }),
		onResume: (handler) => host.onResume?.(handler) ?? (() => {}),
		getDesktopSettings: () => call<DesktopSettingsState>('getDesktopSettings'),
		setDesktopSettings: ({ keepServerRunning, allowOtherDevices, port, publicBaseUrl }) =>
			call<DesktopSettingsState>('setDesktopSettings', {
				keepServerRunning,
				allowOtherDevices,
				port,
				publicBaseUrl: publicBaseUrl ?? null
			}),
		getAppUpdate: () => call<AppUpdateState>('getAppUpdate'),
		checkForAppUpdate: () => call<AppUpdateState>('checkForAppUpdate'),
		setAppUpdateAutomatic: (enabled) => call<AppUpdateState>('setAppUpdateAutomatic', { enabled }),
		applyAppUpdate: async () => {
			await call<null>('applyAppUpdate');
		},
		// Passkeys are for the browser (D57): an app signs in with its device token.
		passkeysSupported: () => Promise.resolve(false),
		createPasskey: () => Promise.reject(passkeysUnsupported()),
		getPasskey: () => Promise.reject(passkeysUnsupported())
	};
}

function passkeysUnsupported(): NativeBridgeError {
	return new NativeBridgeError('unsupported', 'Passkeys are available in the browser only.');
}
