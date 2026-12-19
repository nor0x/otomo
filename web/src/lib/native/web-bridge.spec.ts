import { describe, expect, it, vi } from 'vitest';
import { createWebBridge, type WebEnvironment } from './web-bridge.ts';
import type { FileDto } from './bridge.ts';

function environment(overrides: Partial<WebEnvironment> = {}) {
	const input = Object.assign(new EventTarget(), {
		type: '',
		multiple: false,
		accept: '',
		files: null as File[] | null,
		click: vi.fn()
	});
	const open = vi.fn();
	const navigate = vi.fn();
	const env: WebEnvironment = {
		window: { open, location: { origin: 'https://otomo.test' } as Location },
		document: { createElement: vi.fn(() => input) } as unknown as Document,
		navigator: {},
		upload: vi.fn((file: File) => Promise.resolve({ id: file.name } as FileDto)),
		navigate,
		...overrides
	};
	return { env, input, open, navigate };
}

function notificationMock(permission: NotificationPermission, afterRequest = permission) {
	const created: Array<{
		title: string;
		options?: NotificationOptions;
		onclick: (() => void) | null;
	}> = [];
	const Mock = vi.fn(function (
		this: { onclick: null },
		title: string,
		options?: NotificationOptions
	) {
		this.onclick = null;
		created.push(Object.assign(this, { title, options }));
	}) as unknown as WebEnvironment['Notification'] & { permission: NotificationPermission };
	Object.assign(Mock, {
		permission,
		requestPermission: vi.fn(() => Promise.resolve(afterRequest))
	});
	return { Mock, created };
}

describe('web bridge', () => {
	it('uses the same origin and cookies', async () => {
		const bridge = createWebBridge(environment().env);
		expect(bridge.isNative).toBe(false);
		expect(bridge.platform).toBe('web');
		await expect(bridge.getConnection()).resolves.toEqual({
			baseUrl: '',
			token: null,
			profileId: null
		});
		await expect(bridge.scanQrCode()).resolves.toBeNull();
		await expect(bridge.switchProfile('x')).rejects.toThrow('not available');
	});

	it('shows a notification after asking for permission and navigates on click', async () => {
		const { Mock, created } = notificationMock('default', 'granted');
		const { env, navigate } = environment({ Notification: Mock });
		await createWebBridge(env).notify({ title: 'Approval needed', body: 'shell', route: '/inbox' });
		expect(created).toHaveLength(1);
		expect(created[0].options?.body).toBe('shell');
		created[0].onclick?.();
		expect(navigate).toHaveBeenCalledWith('/inbox');
	});

	it('shows nothing when notifications are denied or unsupported', async () => {
		const { Mock, created } = notificationMock('denied');
		await createWebBridge(environment({ Notification: Mock }).env).notify({
			title: 't',
			body: 'b'
		});
		await createWebBridge(environment().env).notify({ title: 't', body: 'b' });
		expect(created).toHaveLength(0);
	});

	it('sets and clears the app badge when supported', async () => {
		const setAppBadge = vi.fn(() => Promise.resolve());
		const clearAppBadge = vi.fn(() => Promise.resolve());
		const bridge = createWebBridge(environment({ navigator: { setAppBadge, clearAppBadge } }).env);
		await bridge.setBadgeCount(3);
		await bridge.setBadgeCount(0);
		expect(setAppBadge).toHaveBeenCalledWith(3);
		expect(clearAppBadge).toHaveBeenCalledOnce();
	});

	it('puts the theme color into both theme-color tags', async () => {
		const metas = [{ content: '#fcfcfc' }, { content: '#0e0f13' }];
		const querySelectorAll = vi.fn(() => metas);
		const { env } = environment({
			document: { createElement: vi.fn(), querySelectorAll } as unknown as Document
		});
		await createWebBridge(env).setThemeColor({ color: '#0b1d2a', dark: true });
		expect(querySelectorAll).toHaveBeenCalledWith('meta[name="theme-color"]');
		expect(metas.map((m) => m.content)).toEqual(['#0b1d2a', '#0b1d2a']);
	});

	it('picks files with an input element and uploads each', async () => {
		const { env, input } = environment();
		const promise = createWebBridge(env).pickAndUploadFiles({
			multiple: true,
			accept: ['image/*', '.pdf']
		});
		expect(input.type).toBe('file');
		expect(input.multiple).toBe(true);
		expect(input.accept).toBe('image/*,.pdf');
		expect(input.click).toHaveBeenCalled();

		input.files = [new File(['a'], 'a.png'), new File(['b'], 'b.pdf')];
		input.dispatchEvent(new Event('change'));
		await expect(promise).resolves.toEqual([{ id: 'a.png' }, { id: 'b.pdf' }]);
	});

	it('resolves an empty list when the picker is cancelled', async () => {
		const { env, input } = environment();
		const promise = createWebBridge(env).pickAndUploadFiles({ multiple: false });
		input.dispatchEvent(new Event('cancel'));
		await expect(promise).resolves.toEqual([]);
	});

	it('shares with Web Share, or copies the link without it', async () => {
		const share = vi.fn(() => Promise.resolve());
		await createWebBridge(environment({ navigator: { share } }).env).share({ fileId: 'f1' });
		expect(share).toHaveBeenCalledWith({
			title: undefined,
			text: undefined,
			url: 'https://otomo.test/api/files/f1'
		});

		const writeText = vi.fn(() => Promise.resolve());
		const clipboard = { writeText } as unknown as Clipboard;
		await createWebBridge(environment({ navigator: { clipboard } }).env).share({
			url: 'https://x.test'
		});
		expect(writeText).toHaveBeenCalledWith('https://x.test');
	});

	it('opens external links without an opener', async () => {
		const { env, open } = environment();
		await createWebBridge(env).openExternal('https://example.com');
		expect(open).toHaveBeenCalledWith('https://example.com', '_blank', 'noopener,noreferrer');
	});

	describe('web push', () => {
		function pushEnvironment(permission: NotificationPermission, afterRequest = permission) {
			let current: { endpoint: string; unsubscribe: () => Promise<boolean> } | null = null;
			const subscribe = vi.fn((options: PushSubscriptionOptionsInit) => {
				current = {
					endpoint: 'https://push.test/1',
					unsubscribe: vi.fn(() => Promise.resolve(true))
				};
				return Promise.resolve({
					...current,
					options,
					toJSON: () => ({ endpoint: 'https://push.test/1', keys: { p256dh: 'p', auth: 'a' } })
				});
			});
			const registration = {
				pushManager: { subscribe, getSubscription: () => Promise.resolve(current) }
			};
			const register = vi.fn(() => Promise.resolve(registration));
			const serviceWorker = {
				register,
				ready: Promise.resolve(registration),
				getRegistration: vi.fn(() => Promise.resolve(registration))
			} as unknown as ServiceWorkerContainer;
			const { Mock } = notificationMock(permission, afterRequest);
			const { env } = environment({
				navigator: { serviceWorker },
				Notification: Mock,
				pushSupported: true
			});
			return { bridge: createWebBridge(env), subscribe, register };
		}

		it('is unsupported without a service worker or PushManager', async () => {
			expect(await createWebBridge(environment().env).pushState()).toBe('unsupported');
			expect(await createWebBridge(environment().env).subscribePush('AQAB')).toBeNull();
		});

		it('asks for permission, registers the worker and subscribes with the VAPID key', async () => {
			const { bridge, subscribe, register } = pushEnvironment('default', 'granted');
			expect(await bridge.pushState()).toBe('unsubscribed');
			const subscription = await bridge.subscribePush('AQAB');
			expect(subscription?.endpoint).toBe('https://push.test/1');
			expect(register).toHaveBeenCalledWith('/sw.js');
			const options = subscribe.mock.calls[0][0];
			expect(options.userVisibleOnly).toBe(true);
			expect(Array.from(options.applicationServerKey as Uint8Array)).toEqual([1, 0, 1]);
			expect(await bridge.pushState()).toBe('subscribed');
			expect(await bridge.unsubscribePush()).toBe('https://push.test/1');
		});

		it('does not subscribe when permission is refused', async () => {
			const { bridge, subscribe } = pushEnvironment('default', 'denied');
			expect(await bridge.subscribePush('AQAB')).toBeNull();
			expect(subscribe).not.toHaveBeenCalled();
		});
	});

	it('has no desktop settings', async () => {
		const bridge = createWebBridge(environment().env);
		expect((await bridge.getDesktopSettings()).available).toBe(false);
		await expect(
			bridge.setDesktopSettings({
				keepServerRunning: false,
				allowOtherDevices: false,
				port: 5280,
				publicBaseUrl: null
			})
		).rejects.toMatchObject({ name: 'UnsupportedError' });
	});

	it('offers no app lock and no native resume events', async () => {
		const bridge = createWebBridge(environment().env);
		expect(await bridge.getAppLock()).toEqual({ available: false, enabled: false });
		await expect(bridge.setAppLock(true)).rejects.toMatchObject({ name: 'UnsupportedError' });
		const handler = vi.fn();
		bridge.onResume(handler)();
		expect(handler).not.toHaveBeenCalled();
	});

	describe('passkeys', () => {
		const credentialJson = { id: 'abc', type: 'public-key' };
		function webAuthn(overrides: Partial<WebEnvironment> = {}, hostname = 'otomo.test') {
			const parseCreationOptionsFromJSON = vi.fn((o: unknown) => ({ parsed: o }));
			const parseRequestOptionsFromJSON = vi.fn((o: unknown) => ({ parsed: o }));
			const create = vi.fn(() => Promise.resolve({ toJSON: () => credentialJson }));
			const get = vi.fn(() => Promise.resolve({ toJSON: () => credentialJson }));
			const { env } = environment({
				window: { open: vi.fn(), location: { origin: 'x', hostname } as Location },
				navigator: { credentials: { create, get } as unknown as CredentialsContainer },
				publicKeyCredential: {
					parseCreationOptionsFromJSON,
					parseRequestOptionsFromJSON
				} as unknown as WebEnvironment['publicKeyCredential'],
				secureContext: true,
				...overrides
			});
			return { bridge: createWebBridge(env), create, get, parseCreationOptionsFromJSON };
		}

		it('makes and uses a passkey through WebAuthn with the server options', async () => {
			const { bridge, create, get, parseCreationOptionsFromJSON } = webAuthn();
			await expect(bridge.passkeysSupported()).resolves.toBe(true);
			await expect(bridge.createPasskey({ challenge: 'c1' })).resolves.toEqual(credentialJson);
			expect(parseCreationOptionsFromJSON).toHaveBeenCalledWith({ challenge: 'c1' });
			expect(create).toHaveBeenCalledWith({ publicKey: { parsed: { challenge: 'c1' } } });
			await expect(bridge.getPasskey({ challenge: 'c2' })).resolves.toEqual(credentialJson);
			expect(get).toHaveBeenCalledWith({ publicKey: { parsed: { challenge: 'c2' } } });
		});

		it('answers null when the user cancels, and passes other errors on', async () => {
			const { bridge, create, get } = webAuthn();
			create.mockRejectedValueOnce(new DOMException('cancelled', 'NotAllowedError'));
			await expect(bridge.createPasskey({})).resolves.toBeNull();
			get.mockRejectedValueOnce(new DOMException('known', 'InvalidStateError'));
			await expect(bridge.getPasskey({})).rejects.toMatchObject({ name: 'InvalidStateError' });
		});

		it('is not supported without a secure context, the JSON methods or a host name', async () => {
			const cases = [
				webAuthn({ secureContext: false }),
				webAuthn({ publicKeyCredential: undefined }),
				webAuthn({ publicKeyCredential: {} }),
				webAuthn({ navigator: {} }),
				webAuthn({}, '192.168.1.20'),
				webAuthn({}, '[::1]')
			];
			for (const { bridge } of cases) {
				await expect(bridge.passkeysSupported()).resolves.toBe(false);
				await expect(bridge.createPasskey({})).rejects.toThrow('not available');
				await expect(bridge.getPasskey({})).rejects.toThrow('not available');
			}
			await expect(webAuthn({}, 'localhost').bridge.passkeysSupported()).resolves.toBe(true);
		});
	});
});
