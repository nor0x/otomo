// The extra-keys bar of the terminal on touch screens (spec 09 §7).

export interface ExtraKey {
	label: string;
	/** Bytes to send; absent for the Ctrl toggle. */
	sequence?: string;
	ctrl?: boolean;
}

export const extraKeys: ExtraKey[] = [
	{ label: 'Esc', sequence: '\x1b' },
	{ label: 'Tab', sequence: '\t' },
	{ label: 'Ctrl', ctrl: true },
	{ label: '←', sequence: '\x1b[D' },
	{ label: '↑', sequence: '\x1b[A' },
	{ label: '↓', sequence: '\x1b[B' },
	{ label: '→', sequence: '\x1b[C' },
	{ label: '|', sequence: '|' },
	{ label: '~', sequence: '~' },
	{ label: '/', sequence: '/' }
];

/** The control character for a key typed while Ctrl is held (`c` → ETX); other keys pass through. */
export function controlKey(key: string): string {
	const code = key.toUpperCase().charCodeAt(0);
	if (code >= 64 && code <= 95) return String.fromCharCode(code - 64); // @, A–Z, [, \, ], ^, _
	if (key === '?') return '\x7f';
	return key;
}
