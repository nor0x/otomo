import { describe, expect, it, vi } from 'vitest';
import type { NativeBridge } from './bridge.ts';
import {
	followDeepLinks,
	isAppRoute,
	notifyWhenUnfocused,
	toLocalNotification
} from './native-events.ts';

function bridge(isNative = true) {
	const notify = vi.fn<NativeBridge['notify']>(() => Promise.resolve());
	let handler: ((route: string) => void) | undefined;
	const onDeepLink = vi.fn((h: (route: string) => void) => {
		handler = h;
		return () => (handler = undefined);
	});
	return { isNative, notify, onDeepLink, send: (route: string) => handler?.(route) };
}

const unfocused = { hasFocus: () => false };
const focused = { hasFocus: () => true };

describe('app routes', () => {
	it.each(['/', '/inbox', '/agents/a/threads/b?x=1', '/connect?pair=otomo%3A%2F%2Fpair'])(
		'accepts %s',
		(route) => expect(isAppRoute(route)).toBe(true)
	);
	it.each([
		'',
		'inbox',
		'//evil.example',
		'/\\evil.example',
		'https://evil.example/',
		'/a b',
		'/a\nb',
		42
	])('refuses %s', (route) => expect(isAppRoute(route)).toBe(false));
});

describe('local notifications', () => {
	it('notify only in a native app whose window has no focus', async () => {
		const data = { title: 'Approval needed', body: 'run_shell', route: '/inbox' };
		const web = bridge(false);
		const app = bridge();

		expect(await notifyWhenUnfocused(web, unfocused, data)).toBe(false);
		expect(await notifyWhenUnfocused(app, focused, data)).toBe(false);
		expect(await notifyWhenUnfocused(app, unfocused, data)).toBe(true);

		expect(web.notify).not.toHaveBeenCalled();
		expect(app.notify).toHaveBeenCalledExactlyOnceWith(data);
	});

	it('fit the bridge limits: one-line title, no control characters, an app route or none', () => {
		expect(
			toLocalNotification({ title: 'a\nb\tc', body: 'x\u0007y\nz', route: '//evil.example' })
		).toEqual({ title: 'a b c', body: 'xy\nz' });
		const long = toLocalNotification({ title: 't'.repeat(500), body: 'b'.repeat(5000) })!;
		expect(long.title).toHaveLength(200);
		expect(long.body).toHaveLength(2000);
		expect(toLocalNotification({ title: ' ', body: 'only a body' })).toEqual({
			title: 'otomo',
			body: 'only a body'
		});
		expect(toLocalNotification({ title: '', body: '' })).toBeNull();
		expect(toLocalNotification(null)).toBeNull();
	});

	it('ignore a refused notify: the in-app list has the notification', async () => {
		const app = bridge();
		app.notify.mockRejectedValueOnce(new Error('no'));
		expect(await notifyWhenUnfocused(app, unfocused, { title: 'x', body: '' })).toBe(false);
	});
});

describe('deep links', () => {
	it('navigate to app routes only', () => {
		const app = bridge();
		const navigate = vi.fn();
		const off = followDeepLinks(app, navigate, () => true);

		app.send('/inbox');
		app.send('//evil.example');
		app.send('javascript:alert(1)');
		off();
		app.send('/agents');

		expect(navigate.mock.calls).toEqual([['/inbox']]);
	});

	it('follow only /connect links while the app has no server', () => {
		const app = bridge();
		const navigate = vi.fn();
		followDeepLinks(app, navigate, () => false);

		app.send('/inbox');
		app.send('/connect?pair=otomo%3A%2F%2Fpair');
		app.send('/connectx');

		expect(navigate.mock.calls).toEqual([['/connect?pair=otomo%3A%2F%2Fpair']]);
	});
});
