import { describe, expect, it, vi } from 'vitest';
import { handleShortcut } from './shortcuts.ts';

function key(init: {
	key: string;
	ctrlKey?: boolean;
	metaKey?: boolean;
	shiftKey?: boolean;
	preventDefault?: () => void;
}) {
	return {
		altKey: false,
		ctrlKey: false,
		metaKey: false,
		shiftKey: false,
		preventDefault: vi.fn(),
		...init
	} as unknown as KeyboardEvent;
}

describe('handleShortcut', () => {
	it('opens the palette with Ctrl+K and Cmd+K', () => {
		const handlers = { palette: vi.fn(), help: vi.fn() };
		expect(handleShortcut(key({ key: 'k', ctrlKey: true }), handlers)).toBe(true);
		expect(handleShortcut(key({ key: 'K', metaKey: true }), handlers)).toBe(true);
		expect(handlers.palette).toHaveBeenCalledTimes(2);
	});

	it('opens help with Ctrl+/ and ignores other keys', () => {
		const handlers = { palette: vi.fn(), help: vi.fn() };
		const preventDefault = vi.fn();
		expect(handleShortcut(key({ key: '/', ctrlKey: true, preventDefault }), handlers)).toBe(true);
		expect(preventDefault).toHaveBeenCalled();
		expect(handleShortcut(key({ key: 'k' }), handlers)).toBe(false);
		expect(handleShortcut(key({ key: 'k', ctrlKey: true, shiftKey: true }), handlers)).toBe(false);
		expect(handlers.help).toHaveBeenCalledOnce();
		expect(handlers.palette).not.toHaveBeenCalled();
	});

	it('toggles the home safe mode with Ctrl+Shift+H and Cmd+Shift+H', () => {
		const handlers = { palette: vi.fn(), help: vi.fn(), safeMode: vi.fn() };
		expect(handleShortcut(key({ key: 'H', ctrlKey: true, shiftKey: true }), handlers)).toBe(true);
		expect(handleShortcut(key({ key: 'h', metaKey: true, shiftKey: true }), handlers)).toBe(true);
		expect(handleShortcut(key({ key: 'k', ctrlKey: true, shiftKey: true }), handlers)).toBe(false);
		expect(handleShortcut(key({ key: 'h', ctrlKey: true }), handlers)).toBe(false);
		expect(handlers.safeMode).toHaveBeenCalledTimes(2);
		expect(handlers.palette).not.toHaveBeenCalled();
	});
});
