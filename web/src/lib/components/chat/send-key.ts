/**
 * Whether the device's primary input is touch (phones, tablets). On-screen keyboards have no
 * convenient Shift/Ctrl+Enter, so there Enter always adds a new line and only the send button sends.
 */
export function touchPrimary(): boolean {
	return typeof window !== 'undefined' && !!window.matchMedia?.('(pointer: coarse)').matches;
}

/** Whether a keydown in a prompt box should send the prompt instead of adding a new line. */
export function sendsOnKey(
	event: Pick<KeyboardEvent, 'key' | 'shiftKey' | 'ctrlKey' | 'metaKey' | 'isComposing'>,
	enterToSend: boolean,
	touch: boolean = touchPrimary()
): boolean {
	if (event.key !== 'Enter' || event.isComposing || touch) return false;
	return enterToSend ? !event.shiftKey : event.ctrlKey || event.metaKey;
}
