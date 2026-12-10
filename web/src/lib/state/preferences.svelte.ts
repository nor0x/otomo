import { setMode, userPrefersMode } from 'mode-watcher';

export const accents = {
	violet: 265,
	blue: 240,
	teal: 185,
	green: 150,
	orange: 55,
	rose: 10
} as const;

export type Accent = keyof typeof accents;
export type Density = 'comfortable' | 'compact';
export type ThemeMode = 'light' | 'dark' | 'system';

interface Stored {
	accent: Accent;
	density: Density;
	rightPanelWidth: number;
}

// Until UserPreference exists on the server (spec 20), appearance is kept on this device only.
const storageKey = 'otomo.appearance';
const defaults: Stored = { accent: 'violet', density: 'comfortable', rightPanelWidth: 384 };

function read(): Stored {
	try {
		const raw = localStorage.getItem(storageKey);
		const value = raw ? (JSON.parse(raw) as Partial<Stored>) : {};
		return {
			accent: value.accent && value.accent in accents ? value.accent : defaults.accent,
			density: value.density === 'compact' ? 'compact' : 'comfortable',
			rightPanelWidth:
				typeof value.rightPanelWidth === 'number' ? value.rightPanelWidth : defaults.rightPanelWidth
		};
	} catch {
		return { ...defaults };
	}
}

/** Appearance preference (spec 19 §6.1): theme, accent color, density, panel width. */
class Preferences {
	accent = $state<Accent>(defaults.accent);
	density = $state<Density>(defaults.density);
	rightPanelWidth = $state(defaults.rightPanelWidth);

	get theme(): ThemeMode {
		return userPrefersMode.current;
	}

	set theme(value: ThemeMode) {
		setMode(value);
	}

	load(): void {
		Object.assign(this, read());
		this.apply();
	}

	update(change: Partial<Stored>): void {
		Object.assign(this, change);
		const stored: Stored = {
			accent: this.accent,
			density: this.density,
			rightPanelWidth: this.rightPanelWidth
		};
		try {
			localStorage.setItem(storageKey, JSON.stringify(stored));
		} catch {
			// Private mode or storage full: keep the in-memory value.
		}
		this.apply();
	}

	apply(): void {
		const root = document.documentElement;
		root.style.setProperty('--accent-hue', String(accents[this.accent]));
		root.dataset.density = this.density;
	}
}

export const preferences = new Preferences();
