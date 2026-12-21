import { describe, expect, it } from 'vitest';
import type { NativeBridge } from '../../lib/native/bridge.ts';
import { createMauiBridge, type NativeHost } from '../../lib/native/maui-bridge.ts';
import { checks, runChecks } from './checks.ts';

/** Rejects like the injected script: an Error named NativeBridgeError with a code. */
function refuse(code: string): never {
	throw Object.assign(new Error(code), { name: 'NativeBridgeError', code });
}

/** A stand-in for the native side that follows the contract of spec 21 §9.1 (no connection). */
function contractHost(connected = false, platform: NativeHost['platform'] = 'linux'): NativeHost {
	const mobile = platform === 'android' || platform === 'ios';
	const appLock = false;
	const desktopSharing = connected && !mobile;
	const desktopState = {
		available: !mobile,
		keepServerRunning: false,
		allowOtherDevices: desktopSharing,
		port: 5280,
		publicBaseUrl: desktopSharing ? 'http://192.168.1.10:5280' : null,
		sharing: mobile ? 'stopped' : desktopSharing ? 'on' : 'off',
		addresses: mobile ? [] : [{ kind: 'lan', address: '192.168.1.10', interfaceName: 'wlan0' }]
	};
	const updateState = {
		support: mobile ? 'unavailable' : 'notInstalled',
		currentVersion: '0.1.0',
		automatic: !mobile,
		status: 'idle',
		availableVersion: null,
		progress: null,
		checkedAt: null,
		releaseUrl: mobile ? null : 'https://github.com/nor0x/otomo/releases',
		releaseNotes: null
	};
	const invoke = (method: string, args?: object) => {
		const a = (args ?? {}) as Record<string, unknown>;
		const text = (value: unknown) => (typeof value === 'string' ? value : '');
		const route = (r: unknown) => typeof r === 'string' && /^\/(?![/\\])[^\s\\]*$/.test(r);
		const json = JSON.stringify({ method, args: args ?? null });
		if (json.length > 1024 * 1024) refuse('bad_request');
		if (args !== undefined && (typeof args !== 'object' || args === null))
			refuse('invalid_argument');
		switch (method) {
			case 'getConnection':
				return connected
					? { baseUrl: 'http://127.0.0.1:5391', token: 'ote_x', profileId: 'local' }
					: { baseUrl: '', token: null, profileId: null };
			case 'listProfiles':
				return [];
			case 'addProfileByPairing':
				if (!/^https?:\/\//.test(text(a.url)) || !/^[A-Za-z0-9-]{4,32}$/.test(text(a.code)))
					refuse('invalid_argument');
				if (!a.name) refuse('invalid_argument');
				if (text(a.url).startsWith('http://')) {
					const host = new URL(text(a.url)).hostname;
					if (/^10\./.test(host)) {
						if (a.allowPrivateHttp !== true) refuse('confirmation_required');
					} else if (host !== '127.0.0.1' && host !== 'localhost') refuse('invalid_argument');
				}
				return refuse('unsupported');
			case 'switchProfile':
			case 'removeProfile':
				if (!/^[A-Za-z0-9._-]{1,64}$/.test(text(a.profileId)) || text(a.profileId).includes('/'))
					refuse('invalid_argument');
				if (method === 'removeProfile' && a.profileId === 'local' && !mobile)
					refuse('invalid_argument');
				return refuse('not_found');
			case 'scanQrCode':
				return null;
			case 'notify':
				if (!a.title || (a.route !== null && !route(a.route))) refuse('invalid_argument');
				return null;
			case 'setBadgeCount':
				if (!Number.isInteger(a.count) || (a.count as number) < 0) refuse('invalid_argument');
				return null;
			case 'setThemeColor':
				if (!/^#[0-9a-f]{6}$/.test(text(a.color)) || typeof a.dark !== 'boolean')
					refuse('invalid_argument');
				return null;
			case 'pickAndUploadFiles':
				if (typeof a.multiple !== 'boolean') refuse('invalid_argument');
				if (
					a.accept !== null &&
					!(a.accept as string[]).every((x) => /^(\.\w+|\w+\/[\w*]+)$/.test(x))
				)
					refuse('invalid_argument');
				return connected ? [] : refuse('not_connected');
			case 'share':
				if (!a.title && !a.text && !a.url && !a.fileId) refuse('invalid_argument');
				if (a.url !== null && !/^https?:\/\//.test(text(a.url))) refuse('invalid_argument');
				if (a.fileId !== null && !/^[0-9a-f-]{36}$/.test(text(a.fileId)))
					refuse('invalid_argument');
				// The test server has no files: the download answers 404.
				if (a.fileId !== null) refuse(connected ? 'not_found' : 'not_connected');
				return null;
			case 'openExternal':
				if (!/^(https?|mailto):/.test(text(a.url))) refuse('invalid_argument');
				return null;
			case 'getAppLock':
				return { available: mobile, enabled: mobile && appLock };
			case 'setAppLock':
				if (typeof a.enabled !== 'boolean') refuse('invalid_argument');
				if (!mobile) refuse('unsupported');
				// Setting what is set asks nothing; anything else would show the device prompt.
				if (a.enabled !== appLock) refuse('cancelled');
				return null;
			case 'getDesktopSettings':
				return desktopState;
			case 'setDesktopSettings': {
				if (typeof a.keepServerRunning !== 'boolean' || typeof a.allowOtherDevices !== 'boolean')
					refuse('invalid_argument');
				if (!Number.isInteger(a.port) || (a.port as number) < 1024 || (a.port as number) > 65535)
					refuse('invalid_argument');
				if (a.publicBaseUrl !== null && !/^https?:\/\/[^?#]+$/.test(text(a.publicBaseUrl)))
					refuse('invalid_argument');
				if (mobile) refuse('unsupported');
				return { ...desktopState, ...a };
			}
			case 'getAppUpdate':
				return updateState;
			case 'checkForAppUpdate':
				return refuse('unsupported');
			case 'setAppUpdateAutomatic':
				if (typeof a.enabled !== 'boolean') refuse('invalid_argument');
				if (mobile) refuse('unsupported');
				return { ...updateState, automatic: a.enabled };
			case 'applyAppUpdate':
				return refuse('unsupported');
			default:
				return refuse('unknown_method');
		}
	};
	const host: NativeHost = {
		platform,
		version: '0.1.0',
		// A throw becomes a rejection, as with the injected script.
		invoke: (method, args) => Promise.resolve().then(() => invoke(method, args)),
		onDeepLink: () => () => {},
		onResume: () => () => {}
	};
	return Object.freeze(host);
}

function context(host: NativeHost, sideEffects = false) {
	return { host, bridge: createMauiBridge(host), secureContext: true, sideEffects };
}

describe('bridge contract checks', () => {
	it('cover every NativeBridge method', () => {
		const methods: Array<Exclude<keyof NativeBridge, 'platform' | 'isNative'>> = [
			'getConnection',
			'listProfiles',
			'addProfileByPairing',
			'switchProfile',
			'removeProfile',
			'scanQrCode',
			'notify',
			'setBadgeCount',
			'setThemeColor',
			'pushState',
			'subscribePush',
			'unsubscribePush',
			'pickAndUploadFiles',
			'share',
			'openExternal',
			'onDeepLink',
			'getAppLock',
			'setAppLock',
			'onResume',
			'getDesktopSettings',
			'setDesktopSettings',
			'getAppUpdate',
			'checkForAppUpdate',
			'setAppUpdateAutomatic',
			'applyAppUpdate',
			'passkeysSupported',
			'createPasskey',
			'getPasskey'
		];
		const covered = new Set(checks.map((c) => c.method));
		expect(methods.filter((m) => !covered.has(m))).toEqual([]);
	});

	it('pass against a host that follows the contract', async () => {
		const results = await runChecks(context(contractHost()));
		expect(results.filter((r) => r.status === 'fail')).toEqual([]);
		expect(results.filter((r) => r.status === 'skip').map((r) => r.method)).toEqual([
			'notify',
			'share',
			'openExternal'
		]);
	});

	it('run the side-effect calls on request, and upload once connected', async () => {
		const results = await runChecks(context(contractHost(true), true));
		expect(results.filter((r) => r.status !== 'pass')).toEqual([]);
	});

	it('pass against a mobile host that offers the app lock', async () => {
		const results = await runChecks(context(contractHost(true, 'android'), true));
		expect(results.filter((r) => r.status === 'fail')).toEqual([]);
		expect(results.filter((r) => r.method === 'setAppLock').map((r) => r.status)).toEqual([
			'pass',
			'pass'
		]);
	});

	it('fail against a desktop host that offers the app lock', async () => {
		const linux = contractHost();
		const host = Object.freeze({
			...linux,
			invoke: (method: Parameters<NativeHost['invoke']>[0], args?: object) =>
				method === 'getAppLock'
					? Promise.resolve({ available: true, enabled: false })
					: linux.invoke(method, args)
		}) as NativeHost;
		const failed = (await runChecks(context(host))).filter((r) => r.status === 'fail');
		expect(failed.map((r) => r.method)).toEqual(['getAppLock']);
	});

	it('fail against a host that refuses no desktop settings or offers them on mobile', async () => {
		const android = contractHost(false, 'android');
		const host = Object.freeze({
			...android,
			invoke: (method: Parameters<NativeHost['invoke']>[0], args?: object) =>
				method === 'getDesktopSettings'
					? Promise.resolve({
							available: true,
							keepServerRunning: false,
							allowOtherDevices: false,
							port: 22,
							publicBaseUrl: null,
							sharing: 'off',
							addresses: []
						})
					: method === 'setDesktopSettings'
						? Promise.resolve(null)
						: android.invoke(method, args)
		}) as NativeHost;
		const failed = (await runChecks(context(host))).filter((r) => r.status === 'fail');
		expect(failed.map((r) => r.method)).toEqual([
			'getDesktopSettings',
			'setDesktopSettings',
			'setDesktopSettings'
		]);
	});

	it('fail against a host that accepts anything', async () => {
		const lenient = Object.freeze({
			platform: 'linux',
			version: '0.1.0',
			invoke: () => Promise.resolve(null),
			onDeepLink: () => () => {}
		}) as NativeHost;
		const failed = (await runChecks(context(lenient))).filter((r) => r.status === 'fail');
		expect(failed.map((r) => r.method)).toEqual(
			expect.arrayContaining(['dispatcher', 'notify', 'setBadgeCount', 'share', 'openExternal'])
		);
		expect(failed.length).toBeGreaterThan(10);
	});

	it('fail when the page is not a secure context or the host is incomplete', async () => {
		const full = contractHost();
		const host: NativeHost = {
			platform: 'linux',
			invoke: (method, args) => full.invoke(method, args)
		};
		const results = await runChecks({ ...context(host), secureContext: false });
		expect(results.filter((r) => r.method === 'host').map((r) => r.status)).toEqual([
			'fail',
			'fail'
		]);
	});
});
