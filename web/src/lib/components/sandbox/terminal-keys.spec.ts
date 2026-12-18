import { describe, expect, it } from 'vitest';
import { controlKey, extraKeys } from './terminal-keys.ts';

describe('terminal extra keys', () => {
	it('turns letters into control characters', () => {
		expect(controlKey('c')).toBe('\x03');
		expect(controlKey('D')).toBe('\x04');
		expect(controlKey('[')).toBe('\x1b');
		expect(controlKey('?')).toBe('\x7f');
		expect(controlKey('1')).toBe('1');
	});

	it('has Esc, Tab, Ctrl and arrows', () => {
		expect(extraKeys.map((k) => k.label)).toEqual(
			expect.arrayContaining(['Esc', 'Tab', 'Ctrl', '←', '↑', '↓', '→'])
		);
	});
});
