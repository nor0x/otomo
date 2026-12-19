// Safe mode (spec 26 §3): the home page shows Room with the default theme, whatever is configured. `/?safe` turns it on
// for one visit; Ctrl/Cmd+Shift+H toggles it for the tab (session storage).

const storageKey = 'otomo.home.safe';

function stored(): boolean {
	try {
		return typeof sessionStorage !== 'undefined' && sessionStorage.getItem(storageKey) === '1';
	} catch {
		return false;
	}
}

class SafeMode {
	on = $state(stored());

	set(on: boolean): void {
		this.on = on;
		try {
			if (on) sessionStorage.setItem(storageKey, '1');
			else sessionStorage.removeItem(storageKey);
		} catch {
			// Storage unavailable: safe mode lasts until the page reloads.
		}
	}

	toggle(): void {
		this.set(!this.on);
	}
}

export const safeMode = new SafeMode();
