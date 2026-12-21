import type { components } from '#lib/api/schema.d.ts';

export type FileDto = components['schemas']['FileDto'];

export type Platform = 'web' | 'windows' | 'macos' | 'linux' | 'ios' | 'android';

export type PushState = 'unsupported' | 'denied' | 'subscribed' | 'unsubscribed';

/** A server the native app knows (spec 21). */
export interface ServerProfile {
	id: string;
	name: string;
	baseUrl: string;
	isLocal: boolean;
}

export interface Connection {
	/** Empty string means same origin. */
	baseUrl: string;
	/** Bearer token for native apps; null in the browser, which uses the session cookie. */
	token: string | null;
	profileId: string | null;
}

/** Everything platform-specific the SPA may use (spec 19 §5.6). Nothing else touches platform APIs. */
export interface NativeBridge {
	readonly platform: Platform;
	readonly isNative: boolean;
	getConnection(): Promise<Connection>;
	listProfiles(): Promise<ServerProfile[]>;
	/**
	 * Pairs with the server at `url` and switches to it (reloads the app). `http` works for this device and, with
	 * `allowPrivateHttp` after the user confirmed the warning, for a private address; without it such a URL rejects
	 * with `confirmation_required` (spec 21 §6.3).
	 */
	addProfileByPairing(
		url: string,
		code: string,
		name: string,
		options?: { allowPrivateHttp?: boolean }
	): Promise<ServerProfile>;
	/** Reloads the app. */
	switchProfile(profileId: string): Promise<void>;
	removeProfile(profileId: string): Promise<void>;
	/** Mobile only; null if unsupported or cancelled. */
	scanQrCode(): Promise<string | null>;
	notify(n: { title: string; body: string; route?: string }): Promise<void>;
	setBadgeCount(count: number): Promise<void>;
	/**
	 * The app's background behind the system bars (spec 26 §6.7): `color` as `#rrggbb` and whether it is dark, so the
	 * platform draws light or dark bar icons. The browser sets `<meta name="theme-color">`; Android colors the status
	 * and navigation bars; other apps ignore it.
	 */
	setThemeColor(theme: { color: string; dark: boolean }): Promise<void>;
	/** Web Push for this device (spec 15 §7). */
	pushState(): Promise<PushState>;
	/** Asks for permission and subscribes; null if unsupported or refused. */
	subscribePush(vapidPublicKey: string): Promise<PushSubscriptionJSON | null>;
	/** Removes this device's subscription; its endpoint, or null if there was none. */
	unsubscribePush(): Promise<string | null>;
	pickAndUploadFiles(opts: { multiple: boolean; accept?: string[] }): Promise<FileDto[]>;
	/**
	 * Shares text, a URL or a file of the active server. Native apps share a file as a file, downloaded from the server
	 * (`download_failed` when that fails); Linux has no share sheet: it copies text or the URL to the clipboard and saves
	 * a file through a Save dialog (D42).
	 */
	share(data: { title?: string; text?: string; url?: string; fileId?: string }): Promise<void>;
	openExternal(url: string): Promise<void>;
	/** Routes from `otomo://` links and clicked notifications; a pairing link arrives as `/connect?pair=…` (D42). */
	onDeepLink(handler: (route: string) => void): () => void;
	/**
	 * The app lock of this device (spec 21 §6.6, D43): `available` when the device can authenticate (Android 10+ and
	 * iOS with a PIN, passcode or biometrics); never in the browser or the desktop apps.
	 */
	getAppLock(): Promise<AppLockSetting>;
	/**
	 * Turns the app lock on or off after the user passed the device credential; rejects with `cancelled` when they did
	 * not, `unsupported` where there is no lock, and `locked` while the app is locked.
	 */
	setAppLock(enabled: boolean): Promise<void>;
	/**
	 * The native app came back from the background (spec 21 §6.4, D44), with how long it was away. One of the triggers
	 * of the SPA's resume handling; the browser has only its own `visibilitychange`, so it never calls the handler.
	 */
	onResume(handler: (info: { backgroundMs: number }) => void): () => void;
	/**
	 * The desktop settings (spec 21 NA-11, D48, D49): keep the server running, let other devices connect, the fixed port
	 * and the address they use, whether the server serves them now, and this computer's LAN and Tailscale addresses.
	 * `available` only in the desktop apps.
	 */
	getDesktopSettings(): Promise<DesktopSettingsState>;
	/**
	 * Replaces the desktop settings and restarts the embedded server when it has to; resolves with the new state once it
	 * runs again. Rejects with `password_required` when other devices are turned on before the owner has a password,
	 * `not_connected` when this computer's server is not the active one, `invalid_argument` for an address other devices
	 * cannot use, and `unsupported` outside the desktop apps.
	 */
	setDesktopSettings(settings: DesktopSettings): Promise<DesktopSettingsState>;
	/**
	 * The desktop app's own update (spec 24 §5.2, D68): whether this copy can update itself, the version found, the
	 * download's progress and whether it is ready. `support` is `unavailable` in the browser and the mobile apps.
	 */
	getAppUpdate(): Promise<AppUpdateState>;
	/**
	 * Starts a check and, when it finds a newer version, its download; resolves at once with the new state. Rejects with
	 * `unsupported` where this copy cannot update itself.
	 */
	checkForAppUpdate(): Promise<AppUpdateState>;
	/** "Check for and download updates automatically" on this computer; rejects with `unsupported` outside the desktop apps. */
	setAppUpdateAutomatic(enabled: boolean): Promise<AppUpdateState>;
	/**
	 * Installs the ready update: the app stops its server, quits and starts the new version. Resolves just before the app
	 * quits; rejects with `unsupported` when no update is ready and `locked` while the app is locked.
	 */
	applyAppUpdate(): Promise<void>;
	/**
	 * Whether this browser can sign in with a passkey for this server (spec 03 API-11, D57): a secure context with
	 * WebAuthn's JSON methods, on a host name (WebAuthn takes no IP address). Never in the native apps.
	 */
	passkeysSupported(): Promise<boolean>;
	/**
	 * Makes a passkey with the server's creation options (`navigator.credentials.create`); the credential as JSON for
	 * the server, or null when the user cancelled. Rejects with `unsupported` where {@link passkeysSupported} is false.
	 */
	createPasskey(options: PasskeyOptionsJson): Promise<PasskeyCredentialJson | null>;
	/** Signs with a passkey for the server's request options (`navigator.credentials.get`); null when cancelled. */
	getPasskey(options: PasskeyOptionsJson): Promise<PasskeyCredentialJson | null>;
}

/** WebAuthn options as the server sends them (base64url instead of bytes). */
export type PasskeyOptionsJson = Record<string, unknown>;

/** A credential as `PublicKeyCredential.toJSON()` gives it, for the server. */
export type PasskeyCredentialJson = RegistrationResponseJSON | AuthenticationResponseJSON;

/** The desktop settings `setDesktopSettings` takes (D48). */
export interface DesktopSettings {
	keepServerRunning: boolean;
	allowOtherDevices: boolean;
	/** 1024–65535; the server listens on it on every interface while other devices may connect. */
	port: number;
	/** What other devices use (the pairing link's server): `https://…`, or `http://<private address>:<port>`. */
	publicBaseUrl: string | null;
}

/** An address of this computer other devices could use (glossary: network address). */
export interface NetworkAddress {
	kind: 'lan' | 'tailscale';
	address: string;
	interfaceName: string;
}

/** Whether the embedded server serves other devices now (glossary: sharing). */
export type SharingState = 'off' | 'on' | 'portInUse' | 'stopped';

/** What `getDesktopSettings` returns. */
export interface DesktopSettingsState extends DesktopSettings {
	available: boolean;
	sharing: SharingState;
	addresses: NetworkAddress[];
}

/** Whether this copy of the app can update itself (spec 24 §6.1). */
export type AppUpdateSupport =
	'supported' | 'notInstalled' | 'managedElsewhere' | 'disabled' | 'unavailable';

/** Where an app update is (spec 24 §5.2). */
export type AppUpdateStatus =
	'idle' | 'checking' | 'upToDate' | 'downloading' | 'ready' | 'applying' | 'failed';

/** What `getAppUpdate` returns. */
export interface AppUpdateState {
	support: AppUpdateSupport;
	currentVersion: string;
	automatic: boolean;
	status: AppUpdateStatus;
	/** The newer version found, being downloaded or ready. */
	availableVersion: string | null;
	/** 0–100 while downloading. */
	progress: number | null;
	/** ISO 8601 UTC of the last finished check. */
	checkedAt: string | null;
	/** The release page of `availableVersion`, or the releases page; null without a repository. */
	releaseUrl: string | null;
	/** The release notes of `availableVersion` (Markdown from its package, D84); null without them. Untrusted text. */
	releaseNotes: string | null;
}

/** The app lock setting (`NativeBridge.getAppLock()`). */
export interface AppLockSetting {
	available: boolean;
	enabled: boolean;
}

export class UnsupportedError extends Error {
	constructor(feature: string) {
		super(`${feature} is not available in the browser.`);
		this.name = 'UnsupportedError';
	}
}

/**
 * Why a call to the native app failed (spec 21 §9.1). The codes are the native side's
 * `NativeBridgeErrorCodes`; a new code belongs in both lists.
 */
export const nativeBridgeErrorCodes = [
	'bad_request',
	'forbidden',
	'unknown_method',
	'invalid_argument',
	'cancelled',
	'internal_error',
	'not_found',
	'not_connected',
	'unsupported',
	'upload_failed',
	'confirmation_required',
	'pairing_failed',
	'download_failed',
	'locked',
	'password_required'
] as const;

export type NativeBridgeErrorCode = (typeof nativeBridgeErrorCodes)[number];

/** A {@link NativeBridge} call the native app refused or could not do. */
export class NativeBridgeError extends Error {
	readonly code: NativeBridgeErrorCode;

	constructor(code: NativeBridgeErrorCode, message: string) {
		super(message);
		this.name = 'NativeBridgeError';
		this.code = code;
	}
}
