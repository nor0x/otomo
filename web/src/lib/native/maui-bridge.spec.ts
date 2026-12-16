import { describe, expect, it, vi } from 'vitest';
import { NativeBridgeError } from './bridge.ts';
import { createMauiBridge, toNativeBridgeError, type NativeHost } from './maui-bridge.ts';

function host(answer: (method: string, args?: object) => unknown = () => null) {
	const invoke = vi.fn((method: string, args?: object) => Promise.resolve(answer(method, args)));
	const value: NativeHost = { platform: 'linux', version: '0.1.0', invoke };
	return { host: value, invoke };
}

/** An error as the injected script rejects with it (spec 21 §9.1). */
function hostError(code: string, message = 'refused') {
	return Object.assign(new Error(message), { name: 'NativeBridgeError', code });
}

describe('createMauiBridge', () => {
	it('reports the host platform and is native', () => {
		const bridge = createMauiBridge(host().host);
		expect(bridge.platform).toBe('linux');
		expect(bridge.isNative).toBe(true);
	});

	it('sends each method with the arguments object the native side reads', async () => {
		const { host: h, invoke } = host();
		const bridge = createMauiBridge(h);

		await bridge.getConnection();
		await bridge.listProfiles();
		await bridge.addProfileByPairing('https://otomo.test', 'K7QP-M3XD', 'Home');
		await bridge.addProfileByPairing('http://192.168.1.2', 'K7QP-M3XD', 'NAS', {
			allowPrivateHttp: true
		});
		await bridge.switchProfile('p1');
		await bridge.removeProfile('p2');
		await bridge.scanQrCode();
		await bridge.notify({ title: 'T', body: 'B' });
		await bridge.notify({ title: 'T', body: 'B', route: '/inbox' });
		await bridge.setBadgeCount(3);
		await bridge.pickAndUploadFiles({ multiple: true });
		await bridge.pickAndUploadFiles({ multiple: false, accept: ['image/*'] });
		await bridge.share({ text: 'hi' });
		await bridge.share({ title: 'T', text: 'x', url: 'https://otomo.test/a', fileId: 'f1' });
		await bridge.openExternal('https://example.com/');

		expect(invoke.mock.calls).toEqual([
			['getConnection', undefined],
			['listProfiles', undefined],
			[
				'addProfileByPairing',
				{ url: 'https://otomo.test', code: 'K7QP-M3XD', name: 'Home', allowPrivateHttp: false }
			],
			[
				'addProfileByPairing',
				{ url: 'http://192.168.1.2', code: 'K7QP-M3XD', name: 'NAS', allowPrivateHttp: true }
			],
			['switchProfile', { profileId: 'p1' }],
			['removeProfile', { profileId: 'p2' }],
			['scanQrCode', undefined],
			['notify', { title: 'T', body: 'B', route: null }],
			['notify', { title: 'T', body: 'B', route: '/inbox' }],
			['setBadgeCount', { count: 3 }],
			['pickAndUploadFiles', { multiple: true, accept: null }],
			['pickAndUploadFiles', { multiple: false, accept: ['image/*'] }],
			['share', { title: null, text: 'hi', url: null, fileId: null }],
			['share', { title: 'T', text: 'x', url: 'https://otomo.test/a', fileId: 'f1' }],
			['openExternal', { url: 'https://example.com/' }]
		]);
	});

	it('sends only the fields of the contract', async () => {
		const { host: h, invoke } = host();
		const n = { title: 'T', body: 'B', extra: 'not sent' } as { title: string; body: string };
		await createMauiBridge(h).notify(n);
		expect(invoke).toHaveBeenCalledWith('notify', { title: 'T', body: 'B', route: null });
	});

	it('returns results and resolves void methods with undefined', async () => {
		const profile = { id: 'p1', name: 'Home', baseUrl: 'https://otomo.test', isLocal: false };
		const file = { id: 'f1', fileName: 'a.txt' };
		const bridge = createMauiBridge(
			host((method) => {
				switch (method) {
					case 'getConnection':
						return { baseUrl: '', token: null, profileId: null };
					case 'listProfiles':
						return [profile];
					case 'pickAndUploadFiles':
						return [file];
					case 'scanQrCode':
						return undefined;
					default:
						return null;
				}
			}).host
		);

		expect(await bridge.getConnection()).toEqual({ baseUrl: '', token: null, profileId: null });
		expect(await bridge.listProfiles()).toEqual([profile]);
		expect(await bridge.pickAndUploadFiles({ multiple: true })).toEqual([file]);
		expect(await bridge.scanQrCode()).toBeNull();
		expect(await bridge.notify({ title: 'T', body: '' })).toBeUndefined();
		expect(await bridge.setBadgeCount(0)).toBeUndefined();
		expect(await bridge.switchProfile('p1')).toBeUndefined();
	});

	it('rejects with a NativeBridgeError that carries the native code', async () => {
		const invoke = vi.fn(() => Promise.reject(hostError('not_connected', 'No server.')));
		const bridge = createMauiBridge({ platform: 'linux', invoke });

		const error = await bridge.pickAndUploadFiles({ multiple: true }).catch((e: unknown) => e);

		expect(error).toBeInstanceOf(NativeBridgeError);
		expect(error).toMatchObject({
			name: 'NativeBridgeError',
			code: 'not_connected',
			message: 'No server.'
		});
	});

	it('maps unknown codes and other failures to internal_error', () => {
		expect(toNativeBridgeError(hostError('surprise')).code).toBe('internal_error');
		expect(toNativeBridgeError(new TypeError('boom'))).toMatchObject({
			code: 'internal_error',
			message: 'boom'
		});
		expect(toNativeBridgeError('text')).toMatchObject({
			code: 'internal_error',
			message: 'The native call failed.'
		});
		const same = new NativeBridgeError('forbidden', 'x');
		expect(toNativeBridgeError(same)).toBe(same);
	});

	it('keeps Web Push in JavaScript and reports it unsupported', async () => {
		const { host: h, invoke } = host();
		const bridge = createMauiBridge(h);
		expect(await bridge.pushState()).toBe('unsupported');
		expect(await bridge.subscribePush('key')).toBeNull();
		expect(await bridge.unsubscribePush()).toBeNull();
		expect(invoke).not.toHaveBeenCalled();
	});

	it('forwards deep-link handlers to the host, or ignores them without one', () => {
		const off = vi.fn();
		const onDeepLink = vi.fn(() => off);
		const handler = vi.fn();
		expect(createMauiBridge({ ...host().host, onDeepLink }).onDeepLink(handler)).toBe(off);
		expect(onDeepLink).toHaveBeenCalledWith(handler);
		expect(() => createMauiBridge(host().host).onDeepLink(handler)()).not.toThrow();
	});

	it('reads and sets the app lock through the host (spec 21 NA-09)', async () => {
		const { host: h, invoke } = host((method) =>
			method === 'getAppLock' ? { available: true, enabled: false } : null
		);
		const bridge = createMauiBridge(h);

		expect(await bridge.getAppLock()).toEqual({ available: true, enabled: false });
		expect(await bridge.setAppLock(true)).toBeUndefined();
		expect(invoke.mock.calls).toEqual([
			['getAppLock', undefined],
			['setAppLock', { enabled: true }]
		]);
	});

	it('reads and replaces the desktop settings through the host (spec 21 NA-11)', async () => {
		const state = {
			available: true,
			keepServerRunning: false,
			allowOtherDevices: true,
			port: 5280,
			publicBaseUrl: 'http://192.168.1.10:5280',
			sharing: 'on',
			addresses: [{ kind: 'lan', address: '192.168.1.10', interfaceName: 'wlan0' }]
		};
		const { host: h, invoke } = host(() => state);
		const bridge = createMauiBridge(h);

		expect(await bridge.getDesktopSettings()).toEqual(state);
		expect(
			await bridge.setDesktopSettings({
				keepServerRunning: true,
				allowOtherDevices: false,
				port: 5281,
				publicBaseUrl: null
			})
		).toEqual(state);
		expect(invoke.mock.calls).toEqual([
			['getDesktopSettings', undefined],
			[
				'setDesktopSettings',
				{ keepServerRunning: true, allowOtherDevices: false, port: 5281, publicBaseUrl: null }
			]
		]);
	});

	it('rejects with password_required when the owner has no password yet', async () => {
		const h: NativeHost = {
			platform: 'linux',
			invoke: () => Promise.reject(hostError('password_required', 'Set a password first.'))
		};
		await expect(
			createMauiBridge(h).setDesktopSettings({
				keepServerRunning: false,
				allowOtherDevices: true,
				port: 5280,
				publicBaseUrl: 'http://192.168.1.10:5280'
			})
		).rejects.toMatchObject({ name: 'NativeBridgeError', code: 'password_required' });
	});

	it('rejects a call refused behind the lock screen with locked', async () => {
		const h: NativeHost = {
			platform: 'android',
			invoke: () => Promise.reject(hostError('locked', 'The app is locked.'))
		};
		await expect(createMauiBridge(h).openExternal('https://example.com/')).rejects.toMatchObject({
			name: 'NativeBridgeError',
			code: 'locked'
		});
	});

	it('forwards resume handlers to the host, or ignores them without one', () => {
		const off = vi.fn();
		const onResume = vi.fn(() => off);
		const handler = vi.fn();
		expect(createMauiBridge({ ...host().host, onResume }).onResume(handler)).toBe(off);
		expect(onResume).toHaveBeenCalledWith(handler);
		expect(() => createMauiBridge(host().host).onResume(handler)()).not.toThrow();
	});
});
