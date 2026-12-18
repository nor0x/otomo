import { describe, expect, it } from 'vitest';
import { defaultLocale, getLocale, locales, resolveLocale } from './locale.ts';

describe('resolveLocale', () => {
	const supported = ['en', 'de', 'pt-BR'];

	it('takes the first supported language of the list', () => {
		expect(resolveLocale(['fr', 'de-AT', 'en'], supported)).toBe('de');
		expect(resolveLocale(['pt-br'], supported)).toBe('pt-BR');
	});

	it('matches by the primary subtag', () => {
		expect(resolveLocale(['en-GB'], supported)).toBe('en');
	});

	it('falls back to the first supported language', () => {
		expect(resolveLocale(['ja', 'ko'], supported)).toBe('en');
		expect(resolveLocale([], supported)).toBe('en');
	});

	it('is English in v1', () => {
		expect(locales).toEqual(['en']);
		expect(defaultLocale).toBe('en');
		expect(getLocale()).toBe('en');
		expect(resolveLocale(['de-DE', 'fr'])).toBe('en');
	});
});
