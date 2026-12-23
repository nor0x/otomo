import { describe, expect, it } from 'vitest';
import { sendsOnKey } from './send-key.ts';

const key = (
	k: string,
	mods: Partial<Record<'shiftKey' | 'ctrlKey' | 'metaKey' | 'isComposing', boolean>> = {}
) => ({
	key: k,
	shiftKey: false,
	ctrlKey: false,
	metaKey: false,
	isComposing: false,
	...mods
});

describe('sendsOnKey', () => {
	it('sends on Enter and adds a line on Shift+Enter when Enter sends', () => {
		expect(sendsOnKey(key('Enter'), true, false)).toBe(true);
		expect(sendsOnKey(key('Enter', { shiftKey: true }), true, false)).toBe(false);
	});

	it('sends only on Ctrl/⌘+Enter when Enter does not send', () => {
		expect(sendsOnKey(key('Enter'), false, false)).toBe(false);
		expect(sendsOnKey(key('Enter', { ctrlKey: true }), false, false)).toBe(true);
		expect(sendsOnKey(key('Enter', { metaKey: true }), false, false)).toBe(true);
	});

	it('never sends from the keyboard on touch devices', () => {
		expect(sendsOnKey(key('Enter'), true, true)).toBe(false);
		expect(sendsOnKey(key('Enter', { ctrlKey: true }), false, true)).toBe(false);
	});

	it('ignores other keys and IME composition', () => {
		expect(sendsOnKey(key('a'), true, false)).toBe(false);
		expect(sendsOnKey(key('Enter', { isComposing: true }), true, false)).toBe(false);
	});
});
