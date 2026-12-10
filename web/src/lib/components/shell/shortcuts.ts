export interface ShortcutHandlers {
	palette(): void;
	help(): void;
}

/** Global shortcuts (spec 19 §6.2): Ctrl/Cmd+K palette, Ctrl/Cmd+/ help. Returns true if handled. */
export function handleShortcut(event: KeyboardEvent, handlers: ShortcutHandlers): boolean {
	if (!(event.ctrlKey || event.metaKey) || event.altKey || event.shiftKey) return false;
	const key = event.key.toLowerCase();
	if (key === 'k') handlers.palette();
	else if (key === '/') handlers.help();
	else return false;
	event.preventDefault();
	return true;
}
