import {
	NativeBridgeError,
	type AppUpdateState,
	type DesktopSettingsState,
	type NativeBridge,
	type NativeBridgeErrorCode
} from '../../lib/native/bridge.ts';
import {
	toNativeBridgeError,
	type NativeHost,
	type NativeMethod
} from '../../lib/native/maui-bridge.ts';

/** What the checks run against: the injected host and the bridge built on it. */
export interface ContractContext {
	host: NativeHost;
	bridge: NativeBridge;
	/** Whether the page is a secure context (`isSecureContext`). */
	secureContext: boolean;
	/** Also run the calls that show something outside the page (notification, share sheet, …). */
	sideEffects: boolean;
}

export type CheckStatus = 'pass' | 'fail' | 'skip';

export interface CheckResult {
	method: string;
	name: string;
	status: CheckStatus;
	detail: string;
}

/** A check ends with a detail (pass), throws (fail), or returns {@link Skip}. */
class Skip {
	constructor(readonly reason: string) {}
}

interface Check {
	method: keyof NativeBridge | 'host' | 'dispatcher';
	name: string;
	run(ctx: ContractContext): Promise<string | Skip | void> | string | void;
}

class CheckFailed extends Error {}

function fail(message: string): never {
	throw new CheckFailed(message);
}

function describe(value: unknown): string {
	if (value === undefined) return 'undefined';
	try {
		const json = JSON.stringify(value);
		return json.length > 120 ? json.slice(0, 117) + '…' : json;
	} catch {
		return typeof value;
	}
}

/** The call rejects with a {@link NativeBridgeError} with `code`. */
async function rejects(call: () => Promise<unknown>, code: NativeBridgeErrorCode): Promise<string> {
	let result: unknown;
	try {
		result = await call();
	} catch (error) {
		if (!(error instanceof NativeBridgeError))
			fail(`rejected with ${describe(error)}, not a NativeBridgeError`);
		if (error.code !== code) fail(`rejected with ${error.code} (${error.message}), not ${code}`);
		return code;
	}
	fail(`resolved with ${describe(result)}, expected ${code}`);
}

/** The call resolves; its value is checked by `expect`. */
async function resolves<T>(call: () => Promise<T>, expect: (value: T) => void): Promise<string> {
	let value: T;
	try {
		value = await call();
	} catch (error) {
		fail(
			`rejected: ${error instanceof NativeBridgeError ? error.code + ' ' : ''}${describe(error instanceof Error ? error.message : error)}`
		);
	}
	expect(value);
	return `resolved with ${describe(value)}`;
}

const isString = (value: unknown): value is string => typeof value === 'string';
const isNullableString = (value: unknown) => value === null || isString(value);

function isProfile(value: unknown): boolean {
	const p = value as Record<string, unknown> | null;
	return (
		typeof p === 'object' &&
		p !== null &&
		isString(p.id) &&
		isString(p.name) &&
		isString(p.baseUrl) &&
		typeof p.isLocal === 'boolean'
	);
}

function isFileDto(value: unknown): boolean {
	const f = value as Record<string, unknown> | null;
	return (
		typeof f === 'object' &&
		f !== null &&
		isString(f.id) &&
		isString(f.fileName) &&
		isString(f.mimeType) &&
		typeof f.sizeBytes === 'number' &&
		isString(f.origin) &&
		isString(f.createdAt)
	);
}

const desktop = new Set(['linux', 'windows', 'macos']);

async function isConnected(ctx: ContractContext) {
	return (await ctx.bridge.getConnection()).baseUrl !== '';
}

/** Calls the host with a method or arguments the TypeScript types would not allow. */
const raw = (ctx: ContractContext, method: string, args?: unknown) => () =>
	ctx.host.invoke(method as NativeMethod, args as object).catch((error: unknown) => {
		throw toNativeBridgeError(error);
	});

/** The checks, by method. Calls with side effects outside the page run only with `sideEffects`. */
export const checks: Check[] = [
	{
		method: 'host',
		name: '__OTOMO_NATIVE__ has platform, version, invoke, onDeepLink and onResume and is frozen',
		run({ host, bridge }) {
			if (!['windows', 'macos', 'linux', 'ios', 'android'].includes(host.platform))
				fail(`platform is ${describe(host.platform)}`);
			if (!isString(host.version) || host.version === '') fail('version is missing');
			if (typeof host.invoke !== 'function') fail('invoke is not a function');
			if (typeof host.onDeepLink !== 'function') fail('onDeepLink is not a function');
			if (typeof host.onResume !== 'function') fail('onResume is not a function');
			if (!Object.isFrozen(host)) fail('the object is not frozen');
			if (bridge.platform !== host.platform || !bridge.isNative) fail('the bridge does not match');
			return `${host.platform} ${host.version}`;
		}
	},
	{
		method: 'host',
		name: 'the page is a secure context',
		run({ secureContext }) {
			if (!secureContext) fail('isSecureContext is false');
		}
	},
	{
		method: 'dispatcher',
		name: 'an unknown method answers unknown_method',
		run: (ctx) => rejects(raw(ctx, 'noSuchMethod'), 'unknown_method')
	},
	{
		method: 'dispatcher',
		name: 'arguments that are not an object answer invalid_argument',
		run: (ctx) => rejects(raw(ctx, 'setBadgeCount', 3), 'invalid_argument')
	},
	{
		method: 'dispatcher',
		name: 'a request over 1 MiB answers bad_request',
		run: ({ bridge }) =>
			rejects(() => bridge.notify({ title: 'x'.repeat(1_100_000), body: '' }), 'bad_request')
	},
	{
		method: 'getConnection',
		name: 'returns { baseUrl, token, profileId }',
		run: ({ bridge }) =>
			resolves(
				() => bridge.getConnection(),
				(c) => {
					if (!isString(c.baseUrl) || !isNullableString(c.token) || !isNullableString(c.profileId))
						fail(`not a connection: ${describe({ ...c, token: c.token && '…' })}`);
					if (c.baseUrl !== '' && !/^https?:\/\//.test(c.baseUrl))
						fail('baseUrl is not an http(s) URL');
				}
			).then((detail) => detail.replace(/"token":"[^"]*"/, '"token":"…"'))
	},
	{
		method: 'listProfiles',
		name: 'returns an array of { id, name, baseUrl, isLocal }',
		run: ({ bridge }) =>
			resolves(
				() => bridge.listProfiles(),
				(profiles) => {
					if (!Array.isArray(profiles) || !profiles.every(isProfile)) fail('not a profile list');
				}
			)
	},
	{
		method: 'addProfileByPairing',
		name: 'a javascript: URL answers invalid_argument',
		run: ({ bridge }) =>
			rejects(
				() => bridge.addProfileByPairing('javascript:alert(1)', 'K7QP-M3XD', 'Test'),
				'invalid_argument'
			)
	},
	{
		method: 'addProfileByPairing',
		name: 'a malformed code or an empty name answers invalid_argument',
		async run({ bridge }) {
			await rejects(
				() => bridge.addProfileByPairing('https://pairing.invalid', 'K7 QP', 'Test'),
				'invalid_argument'
			);
			return rejects(
				() => bridge.addProfileByPairing('https://pairing.invalid', 'K7QP-M3XD', ''),
				'invalid_argument'
			);
		}
	},
	{
		method: 'addProfileByPairing',
		name: 'http to a host name or a public address answers invalid_argument',
		async run({ bridge }) {
			await rejects(
				() => bridge.addProfileByPairing('http://pairing.invalid', 'K7QP-M3XD', 'Test'),
				'invalid_argument'
			);
			return rejects(
				() => bridge.addProfileByPairing('http://192.0.2.1', 'K7QP-M3XD', 'Test'),
				'invalid_argument'
			);
		}
	},
	{
		method: 'addProfileByPairing',
		name: 'http to a private address without allowPrivateHttp answers confirmation_required',
		run: ({ bridge }) =>
			rejects(
				() => bridge.addProfileByPairing('http://10.255.255.1:5280', 'K7QP-M3XD', 'Test'),
				'confirmation_required'
			)
	},
	{
		method: 'addProfileByPairing',
		name: 'valid arguments reach the profile store (an unreachable server is refused)',
		async run({ bridge }) {
			try {
				const profile = await bridge.addProfileByPairing(
					'https://pairing.invalid',
					'K7QP-M3XD',
					'Contract test'
				);
				fail(`paired with an unreachable server: ${describe(profile)}`);
			} catch (error) {
				if (error instanceof CheckFailed) throw error;
				if (!(error instanceof NativeBridgeError)) fail(`rejected with ${describe(error)}`);
				if (error.code === 'invalid_argument') fail('the arguments were refused');
				return `rejected with ${error.code}`;
			}
		}
	},
	...(['switchProfile', 'removeProfile'] as const).flatMap((method): Check[] => [
		{
			method,
			name: 'an empty or malformed profileId answers invalid_argument',
			async run({ bridge }) {
				await rejects(() => bridge[method](''), 'invalid_argument');
				return rejects(() => bridge[method]('../x'), 'invalid_argument');
			}
		},
		{
			method,
			name: 'an unknown profile answers not_found',
			run: ({ bridge }) => rejects(() => bridge[method]('bridge-contract-missing'), 'not_found')
		}
	]),
	{
		method: 'removeProfile',
		name: 'desktop: the profile of this computer answers invalid_argument; mobile: not_found',
		run: ({ host, bridge }) =>
			rejects(
				() => bridge.removeProfile('local'),
				desktop.has(host.platform) ? 'invalid_argument' : 'not_found'
			)
	},
	{
		method: 'scanQrCode',
		name: 'desktop: resolves with null; mobile: a string or null',
		async run(ctx) {
			if (!desktop.has(ctx.host.platform) && !ctx.sideEffects)
				return new Skip('opens the camera (side effects)');
			return resolves(
				() => ctx.bridge.scanQrCode(),
				(text) => {
					if (desktop.has(ctx.host.platform) ? text !== null : !isNullableString(text))
						fail(`resolved with ${describe(text)}`);
				}
			);
		}
	},
	{
		method: 'notify',
		name: 'an empty title answers invalid_argument',
		run: ({ bridge }) => rejects(() => bridge.notify({ title: '', body: 'x' }), 'invalid_argument')
	},
	{
		method: 'notify',
		name: 'a route to another site answers invalid_argument',
		async run({ bridge }) {
			for (const route of ['//evil.example', '/\\evil.example', 'https://evil.example/'])
				await rejects(() => bridge.notify({ title: 'x', body: '', route }), 'invalid_argument');
			return 'invalid_argument ×3';
		}
	},
	{
		method: 'notify',
		name: 'a valid notification resolves',
		async run({ bridge, sideEffects }) {
			if (!sideEffects) return new Skip('shows a notification (side effects)');
			return resolves(
				() => bridge.notify({ title: 'otomo', body: 'Bridge contract test', route: '/inbox' }),
				(value) => {
					if (value !== undefined) fail(`resolved with ${describe(value)}`);
				}
			);
		}
	},
	{
		method: 'setBadgeCount',
		name: 'a negative or fractional count answers invalid_argument',
		async run({ bridge }) {
			await rejects(() => bridge.setBadgeCount(-1), 'invalid_argument');
			return rejects(() => bridge.setBadgeCount(1.5), 'invalid_argument');
		}
	},
	{
		method: 'setBadgeCount',
		name: 'a count resolves, and 0 clears it again',
		async run({ bridge }) {
			await resolves(
				() => bridge.setBadgeCount(2),
				() => {}
			);
			return resolves(
				() => bridge.setBadgeCount(0),
				() => {}
			);
		}
	},
	{
		method: 'setThemeColor',
		name: 'a color that is not #rrggbb answers invalid_argument',
		async run(ctx) {
			await rejects(
				() => ctx.bridge.setThemeColor({ color: 'red', dark: false }),
				'invalid_argument'
			);
			return rejects(
				raw(ctx, 'setThemeColor', { color: '#0b1d2a', dark: 'yes' }),
				'invalid_argument'
			);
		}
	},
	{
		method: 'setThemeColor',
		name: 'a color resolves',
		run: ({ bridge }) =>
			resolves(
				() => bridge.setThemeColor({ color: '#0b1d2a', dark: true }),
				() => {}
			)
	},
	{
		method: 'pickAndUploadFiles',
		name: 'a non-boolean multiple or a bad accept entry answers invalid_argument',
		async run(ctx) {
			await rejects(raw(ctx, 'pickAndUploadFiles', { multiple: 'yes' }), 'invalid_argument');
			return rejects(
				() => ctx.bridge.pickAndUploadFiles({ multiple: true, accept: ['<script>'] }),
				'invalid_argument'
			);
		}
	},
	{
		method: 'pickAndUploadFiles',
		name: 'without a connection: not_connected, before any dialog; with one: FileDto[]',
		async run(ctx) {
			if (!(await isConnected(ctx)))
				return rejects(() => ctx.bridge.pickAndUploadFiles({ multiple: true }), 'not_connected');
			if (!ctx.sideEffects) return new Skip('opens the file picker (side effects)');
			return resolves(
				() => ctx.bridge.pickAndUploadFiles({ multiple: true }),
				(files) => {
					if (!Array.isArray(files) || !files.every(isFileDto)) fail('not a FileDto list');
				}
			);
		}
	},
	{
		method: 'share',
		name: 'nothing to share, a javascript: URL or a bad fileId answers invalid_argument',
		async run({ bridge }) {
			await rejects(() => bridge.share({}), 'invalid_argument');
			await rejects(() => bridge.share({ url: 'javascript:alert(1)' }), 'invalid_argument');
			return rejects(() => bridge.share({ fileId: 'not-a-guid' }), 'invalid_argument');
		}
	},
	{
		method: 'share',
		name: 'text resolves',
		async run({ bridge, sideEffects }) {
			if (!sideEffects) return new Skip('opens the share sheet (side effects)');
			return resolves(
				() => bridge.share({ text: 'otomo bridge contract test' }),
				() => {}
			);
		}
	},
	{
		method: 'share',
		name: 'a fileId the server does not have: not_found (a file is downloaded first, D42); without a connection: not_connected',
		async run(ctx) {
			const missing = { fileId: '00000000-0000-7000-8000-000000000000' };
			if (!(await isConnected(ctx)))
				return rejects(() => ctx.bridge.share(missing), 'not_connected');
			return rejects(() => ctx.bridge.share(missing), 'not_found');
		}
	},
	{
		method: 'openExternal',
		name: 'a javascript: or file: URL answers invalid_argument',
		async run({ bridge }) {
			await rejects(() => bridge.openExternal('javascript:alert(1)'), 'invalid_argument');
			return rejects(() => bridge.openExternal('file:///etc/passwd'), 'invalid_argument');
		}
	},
	{
		method: 'openExternal',
		name: 'an https URL resolves',
		async run({ bridge, sideEffects }) {
			if (!sideEffects) return new Skip('opens the browser (side effects)');
			return resolves(
				() => bridge.openExternal('https://example.com/'),
				() => {}
			);
		}
	},
	{
		method: 'pushState',
		name: "is 'unsupported' (no native push yet, spec 15 §11)",
		run: ({ bridge }) =>
			resolves(
				() => bridge.pushState(),
				(state) => {
					if (state !== 'unsupported') fail(`resolved with ${describe(state)}`);
				}
			)
	},
	{
		method: 'subscribePush',
		name: 'resolves with null',
		run: ({ bridge }) =>
			resolves(
				() => bridge.subscribePush('BIn-xyz'),
				(value) => {
					if (value !== null) fail(`resolved with ${describe(value)}`);
				}
			)
	},
	{
		method: 'unsubscribePush',
		name: 'resolves with null',
		run: ({ bridge }) =>
			resolves(
				() => bridge.unsubscribePush(),
				(value) => {
					if (value !== null) fail(`resolved with ${describe(value)}`);
				}
			)
	},
	{
		method: 'onDeepLink',
		name: 'returns an unsubscribe function',
		run({ bridge }) {
			const off = bridge.onDeepLink(() => {});
			if (typeof off !== 'function') fail('did not return a function');
			off();
		}
	},
	{
		method: 'getAppLock',
		name: 'returns { available, enabled }; never available on the desktop (D43)',
		run: ({ host, bridge }) =>
			resolves(
				() => bridge.getAppLock(),
				(value) => {
					const v = value as { available?: unknown; enabled?: unknown } | null;
					if (typeof v?.available !== 'boolean' || typeof v.enabled !== 'boolean')
						fail(`resolved with ${describe(value)}`);
					if (desktop.has(host.platform) && (v.available || v.enabled))
						fail(`the desktop offers the app lock: ${describe(value)}`);
					if (v.enabled && !v.available) fail('enabled but not available');
				}
			)
	},
	{
		method: 'setAppLock',
		name: 'a missing or non-boolean enabled answers invalid_argument',
		run: async (ctx) => {
			await rejects(raw(ctx, 'setAppLock', {}), 'invalid_argument');
			return rejects(raw(ctx, 'setAppLock', { enabled: 'true' }), 'invalid_argument');
		}
	},
	{
		method: 'setAppLock',
		name: 'desktop: turning it on answers unsupported; mobile: setting what is set resolves without a prompt',
		async run({ host, bridge }) {
			if (desktop.has(host.platform)) return rejects(() => bridge.setAppLock(true), 'unsupported');
			const { enabled } = await bridge.getAppLock();
			return resolves(
				() => bridge.setAppLock(enabled),
				(value) => {
					if (value !== undefined) fail(`resolved with ${describe(value)}`);
				}
			);
		}
	},
	{
		method: 'getDesktopSettings',
		name: 'returns the settings, sharing and addresses; available only on the desktop (D49)',
		run: ({ host, bridge }) =>
			resolves(
				() => bridge.getDesktopSettings(),
				(value) => {
					const v = value as Partial<DesktopSettingsState> | null;
					if (
						typeof v?.available !== 'boolean' ||
						typeof v.keepServerRunning !== 'boolean' ||
						typeof v.allowOtherDevices !== 'boolean' ||
						!Number.isInteger(v.port) ||
						(v.publicBaseUrl !== null && !isString(v.publicBaseUrl)) ||
						!Array.isArray(v.addresses)
					)
						fail(`resolved with ${describe(value)}`);
					if (v.available !== desktop.has(host.platform))
						fail(`available is ${v.available} on ${host.platform}`);
					if (!['off', 'on', 'portInUse', 'stopped'].includes(v.sharing as string))
						fail(`sharing is ${describe(v.sharing)}`);
					if ((v.port as number) < 1024 || (v.port as number) > 65535) fail(`port is ${v.port}`);
					for (const a of v.addresses) {
						if (
							(a.kind !== 'lan' && a.kind !== 'tailscale') ||
							!/^\d{1,3}(\.\d{1,3}){3}$/.test(a.address) ||
							!isString(a.interfaceName)
						)
							fail(`address ${describe(a)}`);
					}
				}
			)
	},
	{
		method: 'setDesktopSettings',
		name: 'missing booleans, a port out of range or a bad publicBaseUrl answer invalid_argument',
		run: async (ctx) => {
			const valid = { keepServerRunning: false, allowOtherDevices: false, port: 5280 };
			await rejects(raw(ctx, 'setDesktopSettings', { port: 5280 }), 'invalid_argument');
			await rejects(
				raw(ctx, 'setDesktopSettings', { ...valid, allowOtherDevices: 'yes' }),
				'invalid_argument'
			);
			await rejects(raw(ctx, 'setDesktopSettings', { ...valid, port: 80 }), 'invalid_argument');
			await rejects(raw(ctx, 'setDesktopSettings', { ...valid, port: 5280.5 }), 'invalid_argument');
			await rejects(
				raw(ctx, 'setDesktopSettings', { ...valid, publicBaseUrl: 'ftp://192.168.1.10' }),
				'invalid_argument'
			);
			return rejects(
				raw(ctx, 'setDesktopSettings', { ...valid, publicBaseUrl: 'https://a.example/?x=1' }),
				'invalid_argument'
			);
		}
	},
	{
		method: 'setDesktopSettings',
		name: 'mobile: answers unsupported; desktop: saving the current settings resolves with them',
		async run({ host, bridge }) {
			if (!desktop.has(host.platform))
				return rejects(
					() =>
						bridge.setDesktopSettings({
							keepServerRunning: false,
							allowOtherDevices: false,
							port: 5280,
							publicBaseUrl: null
						}),
					'unsupported'
				);
			const current = await bridge.getDesktopSettings();
			const { keepServerRunning, allowOtherDevices, port, publicBaseUrl } = current;
			return resolves(
				() =>
					bridge.setDesktopSettings({ keepServerRunning, allowOtherDevices, port, publicBaseUrl }),
				(value) => {
					if (
						value.keepServerRunning !== keepServerRunning ||
						value.allowOtherDevices !== allowOtherDevices ||
						value.port !== port ||
						value.publicBaseUrl !== publicBaseUrl
					)
						fail(`resolved with ${describe(value)}, not the saved settings`);
				}
			);
		}
	},
	{
		method: 'getAppUpdate',
		name: 'returns the update state; unavailable only on mobile (spec 24 §5.2)',
		run: ({ host, bridge }) =>
			resolves(
				() => bridge.getAppUpdate(),
				(value) => {
					const v = value as Partial<AppUpdateState> | null;
					if (
						!isString(v?.support) ||
						!isString(v.currentVersion) ||
						typeof v.automatic !== 'boolean' ||
						!isNullableString(v.availableVersion) ||
						!isNullableString(v.checkedAt) ||
						!isNullableString(v.releaseUrl) ||
						!isNullableString(v.releaseNotes) ||
						(v.progress !== null && !Number.isInteger(v.progress))
					)
						fail(`resolved with ${describe(value)}`);
					const supports = ['supported', 'notInstalled', 'managedElsewhere', 'disabled'];
					if (
						desktop.has(host.platform) ? !supports.includes(v.support) : v.support !== 'unavailable'
					)
						fail(`support is ${v.support} on ${host.platform}`);
					const statuses = [
						'idle',
						'checking',
						'upToDate',
						'downloading',
						'ready',
						'applying',
						'failed'
					];
					if (!statuses.includes(v.status as string)) fail(`status is ${describe(v.status)}`);
				}
			)
	},
	{
		method: 'checkForAppUpdate',
		name: 'answers unsupported where this copy cannot update itself; else starts a check',
		async run({ bridge, sideEffects }) {
			const state = await bridge.getAppUpdate();
			if (state.support !== 'supported')
				return rejects(() => bridge.checkForAppUpdate(), 'unsupported');
			if (!sideEffects) return new Skip('contacts the update source (side effects)');
			return resolves(
				() => bridge.checkForAppUpdate(),
				(value) => {
					if (value.support !== 'supported') fail(`resolved with ${describe(value)}`);
				}
			);
		}
	},
	{
		method: 'setAppUpdateAutomatic',
		name: 'a missing enabled answers invalid_argument; mobile: unsupported; desktop: saving the setting resolves with it',
		async run(ctx) {
			await rejects(raw(ctx, 'setAppUpdateAutomatic', {}), 'invalid_argument');
			const { host, bridge } = ctx;
			if (!desktop.has(host.platform))
				return rejects(() => bridge.setAppUpdateAutomatic(false), 'unsupported');
			const { automatic } = await bridge.getAppUpdate();
			return resolves(
				() => bridge.setAppUpdateAutomatic(automatic),
				(value) => {
					if (value.automatic !== automatic) fail(`resolved with ${describe(value)}`);
				}
			);
		}
	},
	{
		method: 'applyAppUpdate',
		name: 'answers unsupported while no update is ready',
		async run({ bridge }) {
			const state = await bridge.getAppUpdate();
			if (state.status === 'ready' || state.status === 'applying')
				return new Skip('an update is ready: installing it would quit the app');
			return rejects(() => bridge.applyAppUpdate(), 'unsupported');
		}
	},
	{
		method: 'onResume',
		name: 'returns an unsubscribe function',
		run({ bridge }) {
			const off = bridge.onResume(() => {});
			if (typeof off !== 'function') fail('did not return a function');
			off();
		}
	},
	{
		method: 'passkeysSupported',
		name: 'is false: passkeys are for the browser (D57)',
		run: ({ bridge }) =>
			resolves(
				() => bridge.passkeysSupported(),
				(value) => {
					if (value !== false) fail(`resolved with ${describe(value)}`);
				}
			)
	},
	{
		method: 'createPasskey',
		name: 'answers unsupported',
		run: ({ bridge }) => rejects(() => bridge.createPasskey({}), 'unsupported')
	},
	{
		method: 'getPasskey',
		name: 'answers unsupported',
		run: ({ bridge }) => rejects(() => bridge.getPasskey({}), 'unsupported')
	}
];

/** Runs every check in order; `onResult` sees each result as it comes. */
export async function runChecks(
	ctx: ContractContext,
	onResult: (result: CheckResult) => void = () => {}
): Promise<CheckResult[]> {
	const results: CheckResult[] = [];
	for (const check of checks) {
		let result: CheckResult;
		try {
			const outcome = await check.run(ctx);
			result =
				outcome instanceof Skip
					? { method: check.method, name: check.name, status: 'skip', detail: outcome.reason }
					: { method: check.method, name: check.name, status: 'pass', detail: outcome ?? '' };
		} catch (error) {
			result = {
				method: check.method,
				name: check.name,
				status: 'fail',
				detail: error instanceof Error ? error.message : describe(error)
			};
		}
		results.push(result);
		onResult(result);
	}
	return results;
}
