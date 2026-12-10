import type { components } from '#lib/api/schema.d.ts';

export type FileDto = components['schemas']['FileDto'];

export type Platform = 'web' | 'windows' | 'macos' | 'linux' | 'ios' | 'android';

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
	addProfileByPairing(url: string, code: string, name: string): Promise<ServerProfile>;
	/** Reloads the app. */
	switchProfile(profileId: string): Promise<void>;
	removeProfile(profileId: string): Promise<void>;
	/** Mobile only; null if unsupported or cancelled. */
	scanQrCode(): Promise<string | null>;
	notify(n: { title: string; body: string; route?: string }): Promise<void>;
	setBadgeCount(count: number): Promise<void>;
	pickAndUploadFiles(opts: { multiple: boolean; accept?: string[] }): Promise<FileDto[]>;
	share(data: { title?: string; text?: string; url?: string; fileId?: string }): Promise<void>;
	openExternal(url: string): Promise<void>;
	onDeepLink(handler: (route: string) => void): () => void;
}

export class UnsupportedError extends Error {
	constructor(feature: string) {
		super(`${feature} is not available in the browser.`);
		this.name = 'UnsupportedError';
	}
}
