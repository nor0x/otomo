import { beforeEach, describe, expect, it } from 'vitest';
import { Avatomo } from './avatomo.ts';
import { cacheKey, clearStaticCache, staticAvatar, staticCacheSize } from './static-cache.ts';

describe('static avatar cache', () => {
	beforeEach(() => clearStaticCache());

	it('keys by seed and mood', () => {
		expect(cacheKey('ada', 'happy')).not.toBe(cacheKey('ada', 'neutral'));
		expect(cacheKey('ada', 'happy')).not.toBe(cacheKey('bob', 'happy'));
		// A seed cannot pose as another mood's key: moods have no colon, seeds cannot contain one.
		expect(cacheKey('happy', 'sad')).not.toBe(cacheKey('sad', 'happy'));
	});

	it('keys by look and draws in it', () => {
		const mono = { look: 'mono', color: '#26222e' } as const;
		expect(cacheKey('ada', 'happy', mono)).not.toBe(cacheKey('ada', 'happy'));
		expect(staticAvatar('ada', 'happy', mono)).toBe(
			Avatomo.toDataURI('ada', { mood: 'happy', ...mono })
		);
		expect(staticAvatar('ada', 'happy', mono)).not.toBe(staticAvatar('ada', 'happy'));
	});

	it('returns avatomo data URIs and builds each once', () => {
		const first = staticAvatar('ada', 'sleep');
		expect(first).toBe(Avatomo.toDataURI('ada', { mood: 'sleep' }));
		expect(first).toMatch(/^data:image\/svg\+xml;charset=utf-8,/);
		expect(staticAvatar('ada', 'sleep')).toBe(first);
		expect(staticAvatar('ada')).toBe(Avatomo.toDataURI('ada', { mood: 'neutral' }));
		expect(staticCacheSize()).toBe(2);
	});

	it('drops the least recently used entries past its limit', () => {
		for (let i = 0; i < 650; i++) staticAvatar(`seed-${i}`);
		expect(staticCacheSize()).toBe(600);
	});
});
