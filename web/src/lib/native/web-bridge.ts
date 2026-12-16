import { UnsupportedError, type FileDto, type NativeBridge, type PushState } from './bridge.ts';

/** The push-only service worker in `static/sw.js`. */
export const serviceWorkerUrl = '/sw.js';

/** Browser APIs the web bridge uses; injectable so tests can mock them. */
export interface WebEnvironment {
	window: Pick<Window, 'open' | 'location'>;
	document: Pick<Document, 'createElement'>;
	navigator: Partial<Pick<Navigator, 'share' | 'clipboard'>> & {
		setAppBadge?: (count?: number) => Promise<void>;
		clearAppBadge?: () => Promise<void>;
		serviceWorker?: Pick<ServiceWorkerContainer, 'register' | 'getRegistration' | 'ready'>;
	};
	Notification?: Pick<typeof Notification, 'permission' | 'requestPermission'> &
		(new (title: string, options?: NotificationOptions) => Pick<Notification, 'onclick'>);
	/** Whether `PushManager` exists (Web Push). */
	pushSupported?: boolean;
	upload(file: File): Promise<FileDto>;
	navigate(route: string): void;
}

function base64UrlBytes(value: string): Uint8Array<ArrayBuffer> {
	const base64 = value.replace(/-/g, '+').replace(/_/g, '/');
	const binary = atob(base64 + '='.repeat((4 - (base64.length % 4)) % 4));
	return Uint8Array.from(binary, (c) => c.charCodeAt(0));
}

/** {@link NativeBridge} for a plain browser: same-origin server, cookie session (spec 19 §5.6). */
export function createWebBridge(env: WebEnvironment): NativeBridge {
	return {
		platform: 'web',
		isNative: false,

		getConnection: () => Promise.resolve({ baseUrl: '', token: null, profileId: null }),
		listProfiles: () => Promise.resolve([]),
		addProfileByPairing: () => Promise.reject(new UnsupportedError('Server profiles')),
		switchProfile: () => Promise.reject(new UnsupportedError('Server profiles')),
		removeProfile: () => Promise.reject(new UnsupportedError('Server profiles')),
		scanQrCode: () => Promise.resolve(null),

		async notify({ title, body, route }) {
			const Notifications = env.Notification;
			if (!Notifications) return;
			let permission = Notifications.permission;
			if (permission === 'default') permission = await Notifications.requestPermission();
			if (permission !== 'granted') return;
			const notification = new Notifications(title, { body });
			if (route) notification.onclick = () => env.navigate(route);
		},

		async setBadgeCount(count) {
			if (count > 0) await env.navigator.setAppBadge?.(count);
			else await env.navigator.clearAppBadge?.();
		},

		async pushState(): Promise<PushState> {
			const workers = env.navigator.serviceWorker;
			if (!workers || !env.Notification || !env.pushSupported) return 'unsupported';
			if (env.Notification.permission === 'denied') return 'denied';
			const registration = await workers.getRegistration(serviceWorkerUrl);
			const subscription = await registration?.pushManager.getSubscription();
			return subscription ? 'subscribed' : 'unsubscribed';
		},

		async subscribePush(vapidPublicKey) {
			const workers = env.navigator.serviceWorker;
			const Notifications = env.Notification;
			if (!workers || !Notifications || !env.pushSupported) return null;
			let permission = Notifications.permission;
			if (permission === 'default') permission = await Notifications.requestPermission();
			if (permission !== 'granted') return null;
			await workers.register(serviceWorkerUrl);
			const registration = await workers.ready;
			const subscription =
				(await registration.pushManager.getSubscription()) ??
				(await registration.pushManager.subscribe({
					userVisibleOnly: true,
					applicationServerKey: base64UrlBytes(vapidPublicKey)
				}));
			return subscription.toJSON();
		},

		async unsubscribePush() {
			const registration = await env.navigator.serviceWorker?.getRegistration(serviceWorkerUrl);
			const subscription = await registration?.pushManager.getSubscription();
			if (!subscription) return null;
			await subscription.unsubscribe();
			return subscription.endpoint;
		},

		pickAndUploadFiles({ multiple, accept }) {
			return new Promise<FileDto[]>((resolve, reject) => {
				const input = env.document.createElement('input');
				input.type = 'file';
				input.multiple = multiple;
				if (accept?.length) input.accept = accept.join(',');
				input.addEventListener('cancel', () => resolve([]));
				input.addEventListener('change', () => {
					const files = Array.from(input.files ?? []);
					Promise.all(files.map((f) => env.upload(f))).then(resolve, reject);
				});
				input.click();
			});
		},

		async share({ title, text, url, fileId }) {
			const target =
				url ?? (fileId ? `${env.window.location.origin}/api/files/${fileId}` : undefined);
			if (env.navigator.share) {
				await env.navigator.share({ title, text, url: target });
				return;
			}
			const value = target ?? text;
			if (value && env.navigator.clipboard) await env.navigator.clipboard.writeText(value);
		},

		openExternal(url) {
			env.window.open(url, '_blank', 'noopener,noreferrer');
			return Promise.resolve();
		},

		// Browsers have no deep links beyond normal URLs.
		onDeepLink: () => () => {},

		// The app lock belongs to the mobile apps (spec 21 §6.6); a browser tab has the device's own lock.
		getAppLock: () => Promise.resolve({ available: false, enabled: false }),
		setAppLock: () => Promise.reject(new UnsupportedError('The app lock')),
		getDesktopSettings: () =>
			Promise.resolve({
				available: false,
				keepServerRunning: false,
				allowOtherDevices: false,
				port: 5280,
				publicBaseUrl: null,
				sharing: 'stopped',
				addresses: []
			}),
		setDesktopSettings: () => Promise.reject(new UnsupportedError('Desktop settings')),

		// The SPA's resume handling listens to visibilitychange itself (spec 21 §6.4).
		onResume: () => () => {}
	};
}
