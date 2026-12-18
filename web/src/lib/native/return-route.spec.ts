import { describe, expect, it } from 'vitest';
import { forgetRoute, rememberRoute, takeRememberedRoute } from './return-route.ts';

function memory() {
	const values = new Map<string, string>();
	return {
		values,
		getItem: (k: string) => values.get(k) ?? null,
		setItem: (k: string, v: string) => void values.set(k, v),
		removeItem: (k: string) => void values.delete(k)
	};
}

describe('return route', () => {
	it('gives the remembered route back once', () => {
		const store = memory();
		rememberRoute('/settings/device', 1_000, store);
		expect(takeRememberedRoute(2_000, store)).toBe('/settings/device');
		expect(takeRememberedRoute(2_000, store)).toBeNull();
	});

	it('forgets it after 2 minutes or when asked', () => {
		const store = memory();
		rememberRoute('/settings/device', 0, store);
		expect(takeRememberedRoute(120_001, store)).toBeNull();
		rememberRoute('/settings/device', 0, store);
		forgetRoute(store);
		expect(takeRememberedRoute(1, store)).toBeNull();
	});

	it('takes only same-origin paths', () => {
		const store = memory();
		for (const route of ['https://evil.example/', '//evil.example/x', '/\\evil', 'settings']) {
			rememberRoute(route, 0, store);
			expect(store.values.size).toBe(0);
		}
		store.setItem('otomo.returnTo', JSON.stringify({ route: '//evil.example', until: 10 }));
		expect(takeRememberedRoute(1, store)).toBeNull();
		store.setItem('otomo.returnTo', 'not json');
		expect(takeRememberedRoute(1, store)).toBeNull();
		expect(takeRememberedRoute(1, null)).toBeNull();
	});
});
