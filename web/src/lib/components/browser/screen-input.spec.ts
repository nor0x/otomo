import { describe, expect, it } from 'vitest';
import { keyInput, mouseButton, screenPoint, textInput } from './screen-input.ts';

const key = (
	k: string,
	mods: Partial<{ ctrlKey: boolean; altKey: boolean; metaKey: boolean }> = {}
) => ({
	key: k,
	ctrlKey: false,
	altKey: false,
	metaKey: false,
	...mods
});

describe('screenPoint', () => {
	const box = { left: 100, top: 50, width: 640, height: 600 };

	it('maps a point of the scaled picture to the screen pixel', () => {
		// 1280×800 scaled by 0.5 to 640×400, centered vertically: the picture starts at y = 150.
		expect(screenPoint(100, 150, box, 1280, 800)).toEqual({ x: 0, y: 0 });
		expect(screenPoint(420, 350, box, 1280, 800)).toEqual({ x: 640, y: 400 });
		expect(screenPoint(739.9, 549.9, box, 1280, 800)).toEqual({ x: 1279, y: 799 });
	});

	it('ignores the letterbox and empty boxes', () => {
		expect(screenPoint(300, 100, box, 1280, 800)).toBeNull();
		expect(screenPoint(300, 560, box, 1280, 800)).toBeNull();
		expect(screenPoint(10, 10, { left: 0, top: 0, width: 0, height: 0 }, 1280, 800)).toBeNull();
		expect(screenPoint(10, 10, box, 0, 0)).toBeNull();
	});
});

describe('keyInput', () => {
	it('sends printable characters as text and named keys as presses', () => {
		expect(keyInput(key('a'), 'down')).toEqual({ type: 'text', text: 'a' });
		expect(keyInput(key('Ä'), 'down')).toEqual({ type: 'text', text: 'Ä' });
		expect(keyInput(key('a'), 'up')).toBeNull();
		expect(keyInput(key('Enter'), 'down')).toEqual({ type: 'key', key: 'Enter', action: 'down' });
		expect(keyInput(key('Shift'), 'up')).toEqual({ type: 'key', key: 'Shift', action: 'up' });
		expect(keyInput(key('F5'), 'down')).toEqual({ type: 'key', key: 'F5', action: 'down' });
	});

	it('sends shortcuts as key presses and leaves the rest alone', () => {
		expect(keyInput(key('A', { ctrlKey: true }), 'down')).toEqual({
			type: 'key',
			key: 'a',
			action: 'down'
		});
		expect(keyInput(key('ä', { ctrlKey: true }), 'down')).toBeNull();
		expect(keyInput(key('Unidentified'), 'down')).toBeNull();
		expect(keyInput(key('Dead'), 'down')).toBeNull();
		expect(keyInput({ ...key('a'), isComposing: true }, 'down')).toBeNull();
	});
});

describe('textInput', () => {
	it('turns phone keyboard input into text and key presses', () => {
		expect(textInput('insertText', 'hi')).toEqual([{ type: 'text', text: 'hi' }]);
		expect(textInput('insertText', null)).toEqual([]);
		expect(textInput('deleteContentBackward', null)).toEqual([
			{ type: 'key', key: 'Backspace', action: 'down' },
			{ type: 'key', key: 'Backspace', action: 'up' }
		]);
		expect(textInput('insertLineBreak', null)[0]).toEqual({
			type: 'key',
			key: 'Enter',
			action: 'down'
		});
		expect(textInput('historyUndo', null)).toEqual([]);
	});
});

describe('mouseButton', () => {
	it('keeps left, middle and right', () => {
		expect([0, 1, 2, 3, -1].map(mouseButton)).toEqual([0, 1, 2, null, null]);
	});
});
