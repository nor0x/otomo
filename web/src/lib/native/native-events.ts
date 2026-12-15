import type { NativeBridge } from './bridge.ts';

/**
 * What the SPA does with the native app's integrations (spec 21 §6.4–§6.5, D42): local notifications for
 * `notification.created` while the window is in the background, and deep links (`onDeepLink`) as navigation.
 */

/** The rule of `SpaRoute.IsValid` (spec 21 §9.1): a single leading `/`, no backslash, whitespace or control character. */
export function isAppRoute(route: unknown): route is string {
	return (
		typeof route === 'string' &&
		route.length <= 2048 &&
		// eslint-disable-next-line no-control-regex -- control characters are what the rule refuses
		/^\/(?![/\\])[^\s\\\u0000-\u001f\u007f-\u009f]*$/.test(route)
	);
}

/** The fields of a `notification.created` event (spec 15 §6.5) the app shows. */
export interface NotificationEventData {
	title?: unknown;
	body?: unknown;
	route?: unknown;
}

const maxTitle = 200;
const maxBody = 2000;

function cut(text: string, max: number): string {
	return text.length > max ? text.slice(0, max - 1) + '…' : text;
}

/**
 * The event as `NativeBridge.notify` takes it: the title on one line of at most 200 characters (`otomo` when empty),
 * the body without control characters other than line breaks and tabs, at most 2,000 characters, and the route only
 * when it is a route of the app. Null when there is nothing to show.
 */
export function toLocalNotification(
	data: NotificationEventData | null | undefined
): { title: string; body: string; route?: string } | null {
	if (!data || typeof data !== 'object') return null;
	const title = typeof data.title === 'string' ? data.title : '';
	const body = typeof data.body === 'string' ? data.body : '';
	if (!title.trim() && !body.trim()) return null;
	// eslint-disable-next-line no-control-regex -- control characters are removed
	const line = title.replace(/[\s\u0000-\u001f\u007f-\u009f]+/g, ' ').trim();
	// eslint-disable-next-line no-control-regex -- control characters other than \t \n \r are removed
	const text = body.replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/g, '');
	const notification: { title: string; body: string; route?: string } = {
		title: cut(line || 'otomo', maxTitle),
		body: cut(text, maxBody)
	};
	if (isAppRoute(data.route)) notification.route = data.route;
	return notification;
}

/**
 * Shows `data` as a local OS notification when the app runs natively and its window does not have focus (spec 21
 * §6.4); the browser has Web Push for that. Failures are ignored: the in-app notification list has the notification.
 */
export async function notifyWhenUnfocused(
	bridge: Pick<NativeBridge, 'isNative' | 'notify'>,
	doc: Pick<Document, 'hasFocus'>,
	data: NotificationEventData | null | undefined
): Promise<boolean> {
	if (!bridge.isNative || doc.hasFocus()) return false;
	const notification = toLocalNotification(data);
	if (!notification) return false;
	try {
		await bridge.notify(notification);
		return true;
	} catch {
		return false;
	}
}

/**
 * Opens deep links (and clicked notifications) as navigation. Routes are checked again; while the app has no server
 * (`connected` false), only `/connect` links are followed. Returns the unsubscribe function.
 */
export function followDeepLinks(
	bridge: Pick<NativeBridge, 'onDeepLink'>,
	navigate: (route: string) => void,
	connected: () => boolean
): () => void {
	return bridge.onDeepLink((route) => {
		if (!isAppRoute(route)) return;
		if (!connected() && route.split('?')[0] !== '/connect') return;
		navigate(route);
	});
}
