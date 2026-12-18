export interface ShortcutHandlers {
	palette(): void;
	help(): void;
	/** Ctrl/Cmd+Shift+H: the home page's safe mode for this tab (spec 26 §3). */
	safeMode?(): void;
}

/**
 * Global shortcuts (spec 19 §6.2): Ctrl/Cmd+K palette, Ctrl/Cmd+/ help, Ctrl/Cmd+Shift+H home safe mode. Returns true
 * if handled.
 */
export function handleShortcut(event: KeyboardEvent, handlers: ShortcutHandlers): boolean {
	if (!(event.ctrlKey || event.metaKey) || event.altKey) return false;
	const key = event.key.toLowerCase();
	if (event.shiftKey) {
		if (key !== 'h' || !handlers.safeMode) return false;
		handlers.safeMode();
	} else if (key === 'k') handlers.palette();
	else if (key === '/') handlers.help();
	else return false;
	event.preventDefault();
	return true;
}
