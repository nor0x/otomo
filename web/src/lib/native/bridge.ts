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
	'download_failed'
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
