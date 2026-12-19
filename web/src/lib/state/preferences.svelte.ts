import { setMode, userPrefersMode } from 'mode-watcher';
import { setCodeTheme } from '#lib/components/markdown/code-theme.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';
import { PreferenceDoc, type PreferenceApi } from './preference-doc.svelte.ts';

// The appearance and chat preferences (spec 20 §4.1, ST-03), stored on the server per user and followed live through
// `preferences.updated`. The documents' schemas are in src/Otomo.Server/Preferences/Schemas/.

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
export type ChatWidth = 'narrow' | 'normal' | 'wide';
/** How much avatars move (spec 23 §6.3). */
export type AvatarMotion = 'auto' | 'lively' | 'calm' | 'still';
export const avatarMotions: readonly AvatarMotion[] = ['auto', 'lively', 'calm', 'still'];

export const codeThemes = [
	'github',
	'github-dark',
	'github-light',
	'github-dark-dimmed',
	'one-dark-pro',
	'dracula',
	'nord',
	'min-light',
	'min-dark'
] as const;
export type CodeTheme = (typeof codeThemes)[number];

export interface Appearance {
	theme: ThemeMode;
	accent: Accent;
	density: Density;
	fontSize: number;
	codeTheme: CodeTheme;
	chatWidth: ChatWidth;
	rightPanelWidth: number;
	avatarMotion: AvatarMotion;
	/** A home theme whose tokens apply to the whole app (spec 26 §6.7), or null for the default theme. */
	appTheme: string | null;
}

export interface ChatPreferences {
	enterToSend: boolean;
	showReasoning: 'expanded' | 'collapsed' | 'hidden';
	toolCards: 'compact' | 'detailed';
	defaultSubmitMode: 'steer' | 'queue';
	rightPanelDefault: 'none' | 'artifacts';
}

export const fontSizes = { min: 12, max: 20 } as const;
export const panelWidths = { min: 280, max: 1200 } as const;

export const appearanceDefaults: Appearance = {
	theme: 'system',
	accent: 'violet',
	density: 'comfortable',
	fontSize: 16,
	codeTheme: 'github',
	chatWidth: 'normal',
	rightPanelWidth: 384,
	avatarMotion: 'auto',
	appTheme: null
};

export const chatDefaults: ChatPreferences = {
	enterToSend: true,
	showReasoning: 'collapsed',
	toolCards: 'compact',
	defaultSubmitMode: 'steer',
	rightPanelDefault: 'none'
};

const chatWidths: Record<ChatWidth, string> = { narrow: '42rem', normal: '48rem', wide: '64rem' };

const themeRefPattern =
	/^[a-z0-9][a-z0-9-]{0,39}\/[a-z0-9][a-z0-9-]{0,39}#[a-z0-9][a-z0-9-]{0,39}$/;

function pick<T extends string>(value: unknown, allowed: readonly T[], fallback: T): T {
	return typeof value === 'string' && (allowed as readonly string[]).includes(value)
		? (value as T)
		: fallback;
}

function int(value: unknown, min: number, max: number, fallback: number): number {
	return typeof value === 'number' && Number.isInteger(value) && value >= min && value <= max
		? value
		: fallback;
}

/** A document from the server (or an older client) as a complete, valid appearance. */
export function normalizeAppearance(value: unknown): Appearance {
	const v = (value && typeof value === 'object' ? value : {}) as Record<string, unknown>;
	const d = appearanceDefaults;
	return {
		theme: pick(v.theme, ['light', 'dark', 'system'], d.theme),
		accent: pick(v.accent, Object.keys(accents) as Accent[], d.accent),
		density: pick(v.density, ['comfortable', 'compact'], d.density),
		fontSize: int(v.fontSize, fontSizes.min, fontSizes.max, d.fontSize),
		codeTheme: pick(v.codeTheme, codeThemes, d.codeTheme),
		chatWidth: pick(v.chatWidth, ['narrow', 'normal', 'wide'], d.chatWidth),
		rightPanelWidth: int(v.rightPanelWidth, panelWidths.min, panelWidths.max, d.rightPanelWidth),
		avatarMotion: pick(v.avatarMotion, avatarMotions, d.avatarMotion),
		appTheme: typeof v.appTheme === 'string' && themeRefPattern.test(v.appTheme) ? v.appTheme : null
	};
}

export function normalizeChat(value: unknown): ChatPreferences {
	const v = (value && typeof value === 'object' ? value : {}) as Record<string, unknown>;
	const d = chatDefaults;
	return {
		enterToSend: typeof v.enterToSend === 'boolean' ? v.enterToSend : d.enterToSend,
		showReasoning: pick(v.showReasoning, ['expanded', 'collapsed', 'hidden'], d.showReasoning),
		toolCards: pick(v.toolCards, ['compact', 'detailed'], d.toolCards),
		defaultSubmitMode: pick(v.defaultSubmitMode, ['steer', 'queue'], d.defaultSubmitMode),
		rightPanelDefault: pick(v.rightPanelDefault, ['none', 'artifacts'], d.rightPanelDefault)
	};
}

/** Where UI-01 kept appearance on the device before spec 20; read once and moved to the server. */
export const legacyStorageKey = 'otomo.appearance';

/** mode-watcher's own key for the theme (it still caches the theme there for the first paint). */
export const modeStorageKey = 'mode-watcher-mode';

/** The legacy device values worth keeping, or null when there are none. */
export function readLegacyAppearance(
	storage: Pick<Storage, 'getItem'> | null
): Partial<Appearance> | null {
	let stored: Record<string, unknown> | null;
	let mode: string | null;
	try {
		const raw = storage?.getItem(legacyStorageKey);
		stored = raw ? (JSON.parse(raw) as Record<string, unknown>) : null;
		mode = storage?.getItem(modeStorageKey) ?? null;
	} catch {
		return null;
	}
	const result: Partial<Appearance> = {};
	if (stored) {
		if (typeof stored.accent === 'string' && stored.accent in accents)
			result.accent = stored.accent as Accent;
		if (stored.density === 'compact' || stored.density === 'comfortable')
			result.density = stored.density;
		if (typeof stored.rightPanelWidth === 'number')
			result.rightPanelWidth = int(
				Math.round(stored.rightPanelWidth),
				panelWidths.min,
				panelWidths.max,
				appearanceDefaults.rightPanelWidth
			);
	}
	if (mode === 'light' || mode === 'dark') result.theme = mode;
	return Object.keys(result).length > 0 ? result : null;
}

/** Appearance (theme, accent, density, font size, code theme, chat width, panel width) and chat behavior. */
class Preferences {
	readonly appearanceDoc: PreferenceDoc<Appearance>;
	readonly chatDoc: PreferenceDoc<ChatPreferences>;
	/** The scheme an app theme with one scheme needs (spec 26 §6.7); it wins over `theme` while set. */
	forcedMode = $state<'light' | 'dark' | null>(null);

	constructor(api?: PreferenceApi) {
		this.appearanceDoc = new PreferenceDoc('appearance', normalizeAppearance, api);
		this.chatDoc = new PreferenceDoc('chat', normalizeChat, api);
	}

	get appearance(): Appearance {
		return this.appearanceDoc.value;
	}

	get chat(): ChatPreferences {
		return this.chatDoc.value;
	}

	get theme(): ThemeMode {
		return this.appearance.theme;
	}

	get accent(): Accent {
		return this.appearance.accent;
	}

	get density(): Density {
		return this.appearance.density;
	}

	get rightPanelWidth(): number {
		return this.appearance.rightPanelWidth;
	}

	/** Changes appearance now and saves it to the server. */
	update(change: Partial<Appearance>): Promise<void> {
		const done = this.appearanceDoc.change((current) => ({ ...current, ...change }));
		this.apply();
		return done;
	}

	updateChat(change: Partial<ChatPreferences>): Promise<void> {
		return this.chatDoc.change((current) => ({ ...current, ...change }));
	}

	/**
	 * Loads both documents and follows their changes (`preferences.updated`). On the first load after spec 20, values
	 * the device kept in localStorage (UI-01) are saved to the server once and removed. Returns the cleanup.
	 */
	start(hub: Pick<RealtimeHub, 'on' | 'onResynced'>): () => void {
		const offs = [this.appearanceDoc.follow(hub), this.chatDoc.follow(hub)];
		void this.appearanceDoc.load().then(() => this.#migrate());
		void this.chatDoc.load();
		return () => offs.forEach((off) => off());
	}

	async #migrate(): Promise<void> {
		let storage: Storage;
		try {
			storage = localStorage;
		} catch {
			return;
		}
		const legacy = readLegacyAppearance(storage);
		if (!legacy) return;
		if (this.appearanceDoc.loaded && this.appearanceDoc.isDefault) {
			try {
				await this.update(legacy);
			} catch {
				return; // keep the old values for the next start
			}
		}
		storage.removeItem(legacyStorageKey);
	}

	/** Puts the appearance on the page (CSS variables, data attributes, mode-watcher's theme, code highlighting). */
	apply(): void {
		const a = this.appearance;
		const root = document.documentElement;
		root.style.setProperty('--accent-hue', String(accents[a.accent]));
		root.style.setProperty('--chat-width', chatWidths[a.chatWidth]);
		root.style.fontSize = a.fontSize === appearanceDefaults.fontSize ? '' : `${a.fontSize}px`;
		root.dataset.density = a.density;
		// Until the server's document is here, mode-watcher keeps the theme it cached for the first paint.
		const wanted = this.forcedMode ?? a.theme;
		if ((this.appearanceDoc.loaded || this.forcedMode) && userPrefersMode.current !== wanted)
			setMode(wanted);
		setCodeTheme(a.codeTheme);
	}
}

export const preferences = new Preferences();
