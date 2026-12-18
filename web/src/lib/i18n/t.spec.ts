import { describe, expect, it } from 'vitest';
import { t, type MessageKey } from './t.ts';

describe('t', () => {
	it('returns the English text', () => {
		expect(t('nav.overview')).toBe('Overview');
	});

	it('fills placeholders and keeps unknown ones', () => {
		expect(t('room.greeting.morning', { name: 'Ada' })).toBe('Good morning, Ada');
		expect(t('overview.server', { version: '1.0' })).toBe('Server 1.0 · {mode} mode');
	});

	it('returns the key for missing strings', () => {
		expect(t('does.not.exist' as MessageKey)).toBe('does.not.exist');
	});
});

describe('t with plural forms', () => {
	it('picks the form by count with the language rules', () => {
		expect(t('artifacts.fileCount', { count: 1 })).toBe('1 file');
		expect(t('artifacts.fileCount', { count: 0 })).toBe('0 files');
		expect(t('artifacts.fileCount', { count: 2 })).toBe('2 files');
	});

	it('uses the other form when count is not a number', () => {
		expect(t('artifacts.fileCount', { count: '1' })).toBe('1 files');
		expect(t('artifacts.fileCount')).toBe('{count} files');
	});
});
