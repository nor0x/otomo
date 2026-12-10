import { describe, expect, it } from 'vitest';
import { t, type MessageKey } from './t.ts';

describe('t', () => {
	it('returns the English text', () => {
		expect(t('nav.overview')).toBe('Overview');
	});

	it('fills placeholders and keeps unknown ones', () => {
		expect(t('overview.greeting', { name: 'Ada' })).toBe('Hello, Ada');
		expect(t('overview.server', { version: '1.0' })).toBe('Server 1.0 · {mode} mode');
	});

	it('returns the key for missing strings', () => {
		expect(t('does.not.exist' as MessageKey)).toBe('does.not.exist');
	});
});
