// Turns pointer and keyboard events on the live view into screen input messages (spec 10 §5.3). Pure, so it is
// unit-tested; browser-screen.svelte wires it to the canvas.

export type ScreenInput =
	| {
			type: 'mouse';
			x: number;
			y: number;
			button?: number;
			action: 'down' | 'up' | 'move' | 'wheel';
			deltaY?: number;
	  }
	| { type: 'key'; key: string; action: 'down' | 'up' }
	| { type: 'text'; text: string };

/** The first byte of a frame message: a JPEG image follows. */
export const jpegFrame = 1;

export interface Box {
	left: number;
	top: number;
	width: number;
	height: number;
}

/**
 * The screen pixel under a point of an element that shows a `width`×`height` screen scaled to fit (`object-fit:
 * contain`); null outside the picture (the letterbox bars).
 */
export function screenPoint(
	clientX: number,
	clientY: number,
	box: Box,
	width: number,
	height: number
): { x: number; y: number } | null {
	if (box.width <= 0 || box.height <= 0 || width <= 0 || height <= 0) return null;
	const scale = Math.min(box.width / width, box.height / height);
	const left = box.left + (box.width - width * scale) / 2;
	const top = box.top + (box.height - height * scale) / 2;
	const x = (clientX - left) / scale;
	const y = (clientY - top) / scale;
	if (x < 0 || y < 0 || x >= width || y >= height) return null;
	return { x: Math.floor(x), y: Math.floor(y) };
}

/** Keys sent as key presses; every other single character is sent as text. */
const namedKeys = new Set([
	'Enter',
	'Backspace',
	'Tab',
	'Escape',
	'Delete',
	'Insert',
	'Home',
	'End',
	'PageUp',
	'PageDown',
	'ArrowUp',
	'ArrowDown',
	'ArrowLeft',
	'ArrowRight',
	'Shift',
	'Control',
	'Alt',
	'Meta',
	'AltGraph',
	'CapsLock',
	'ContextMenu'
]);

const functionKey = /^F([1-9]|1\d|2[0-4])$/;

interface KeyLike {
	key: string;
	ctrlKey: boolean;
	altKey: boolean;
	metaKey: boolean;
	isComposing?: boolean;
}

/**
 * What a key event sends: printable characters (without Ctrl, Alt or Meta) as text on key down, so the sandbox
 * types them whatever its keyboard layout; named keys and shortcuts as key down/up. Null: nothing (the event is
 * left to the page, e.g. a phone keyboard's `Unidentified` key, which arrives as an input event instead).
 */
export function keyInput(event: KeyLike, action: 'down' | 'up'): ScreenInput | null {
	if (event.isComposing) return null;
	const { key } = event;
	if (namedKeys.has(key) || functionKey.test(key)) return { type: 'key', key, action };
	if ([...key].length !== 1) return null;
	if (event.ctrlKey || event.altKey || event.metaKey) {
		return /^[A-Za-z0-9]$/.test(key) ? { type: 'key', key: key.toLowerCase(), action } : null;
	}
	return action === 'down' ? { type: 'text', text: key } : null;
}

/** What an `input` event of the phone keyboard's text field sends. */
export function textInput(inputType: string, data: string | null): ScreenInput[] {
	switch (inputType) {
		case 'insertText':
		case 'insertReplacementText':
		case 'insertCompositionText':
			return data ? [{ type: 'text', text: data }] : [];
		case 'insertLineBreak':
		case 'insertParagraph':
			return press('Enter');
		case 'deleteContentBackward':
			return press('Backspace');
		case 'deleteContentForward':
			return press('Delete');
		default:
			return [];
	}
}

function press(key: string): ScreenInput[] {
	return [
		{ type: 'key', key, action: 'down' },
		{ type: 'key', key, action: 'up' }
	];
}

/** `MouseEvent.button` → the protocol's button (0 left, 1 middle, 2 right); touch and pen are the left button. */
export function mouseButton(button: number): number | null {
	return button >= 0 && button <= 2 ? button : null;
}
