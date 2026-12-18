import { goto } from '$app/navigation';
import { uploadFile } from '#lib/api/client.ts';
import type { NativeBridge } from './bridge.ts';
import { createMauiBridge, type NativeHost } from './maui-bridge.ts';
import { createWebBridge } from './web-bridge.ts';

declare global {
	interface Window {
		__OTOMO_NATIVE__?: NativeHost;
	}
}

let bridge: NativeBridge | undefined;

/** The bridge for this platform, chosen once by `window.__OTOMO_NATIVE__` (spec 19 §5.6). */
export function getBridge(): NativeBridge {
	bridge ??= window.__OTOMO_NATIVE__
		? createMauiBridge(window.__OTOMO_NATIVE__)
		: createWebBridge({
				window,
				document,
				navigator,
				Notification: 'Notification' in window ? window.Notification : undefined,
				pushSupported: 'PushManager' in window,
				publicKeyCredential:
					'PublicKeyCredential' in window ? window.PublicKeyCredential : undefined,
				secureContext: window.isSecureContext,
				upload: uploadFile,
				navigate: (route) => void goto(route)
			});
	return bridge;
}

export type { NativeBridge, NativeBridgeErrorCode, PushState } from './bridge.ts';
export { NativeBridgeError } from './bridge.ts';
