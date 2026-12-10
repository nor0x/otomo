import { UnsupportedError, type FileDto, type NativeBridge } from './bridge.ts';

/** Browser APIs the web bridge uses; injectable so tests can mock them. */
export interface WebEnvironment {
	window: Pick<Window, 'open' | 'location'>;
	document: Pick<Document, 'createElement'>;
	navigator: Partial<Pick<Navigator, 'share' | 'clipboard'>> & {
		setAppBadge?: (count?: number) => Promise<void>;
		clearAppBadge?: () => Promise<void>;
	};
	Notification?: Pick<typeof Notification, 'permission' | 'requestPermission'> &
		(new (title: string, options?: NotificationOptions) => Pick<Notification, 'onclick'>);
	upload(file: File): Promise<FileDto>;
	navigate(route: string): void;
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
		onDeepLink: () => () => {}
	};
}
