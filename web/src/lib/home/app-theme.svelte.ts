import { getConnection } from '#lib/api/client.ts';
import { getAppThemes, type AppTheme } from '#lib/api/home.ts';
import type { NativeBridge } from '#lib/native/bridge.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';
import { preferences } from '#lib/state/preferences.svelte.ts';
import { toRgb } from './contrast.ts';
import { assetPaths, loadAssets, replaceAssets, revokeAssets } from './assets.ts';
import { safeMode } from './safe-mode.svelte.ts';
import { surfaceTheme } from './surface.ts';

// The app theme (spec 26 §6.7): the tokens of `appearance.appTheme` as custom properties on the root element, so the
// rail, chats, settings and dialogs take them. Never the theme's CSS or background. A theme with one scheme sets the
// app's mode while it applies. Only themes the server lists qualify (app-wide, passing contrast); an unknown or
// withdrawn choice, and safe mode, show the default theme. The last applied tokens are kept for the first paint.

export const appThemeStorageKey = 'otomo.appTheme';

/** What the root element gets for a theme in a scheme. */
export interface AppliedAppTheme {
	ref: string;
	scheme: 'light' | 'dark' | null;
	properties: [string, string][];
	fonts: { body: boolean; heading: boolean; mono: boolean };
	fontFaces: string;
}

/** The theme's tokens for the app in light or dark mode (its scheme's when it has one). */
export function appliedAppTheme(theme: AppTheme, dark: boolean): AppliedAppTheme {
	const surface = surfaceTheme(theme.theme, dark);
	return {
		ref: theme.ref,
		scheme: surface.scheme,
		properties: surface.properties,
		fonts: surface.fonts,
		fontFaces: surface.fontFaces
	};
}

/** The theme to apply: none in safe mode, for no choice, or for a choice that does not qualify (any longer). */
export function chosenAppTheme(
	themes: readonly AppTheme[],
	choice: string | null,
	safe: boolean
): AppTheme | null {
	if (safe || !choice) return null;
	return themes.find((theme) => theme.ref === choice) ?? null;
}

function readCache(): AppliedAppTheme | null {
	try {
		const text = localStorage.getItem(appThemeStorageKey);
		if (!text) return null;
		const value = JSON.parse(text) as AppliedAppTheme;
		return Array.isArray(value.properties) && typeof value.ref === 'string'
			? { ...value, fontFaces: '' }
			: null;
	} catch {
		return null;
	}
}

function writeCache(value: AppliedAppTheme | null): void {
	try {
		if (value)
			localStorage.setItem(appThemeStorageKey, JSON.stringify({ ...value, fontFaces: '' }));
		else localStorage.removeItem(appThemeStorageKey);
	} catch {
		// Storage unavailable: the first paint shows the default theme.
	}
}

class AppThemeState {
	/** The qualifying themes, or null until they are loaded. */
	themes = $state<AppTheme[] | null>(null);
	/** What is on the root element now. */
	applied = $state<AppliedAppTheme | null>(null);

	/** The properties on the root element now (plain, so the effect that applies them does not depend on them). */
	#properties: [string, string][] = [];
	#themeColor = '';
	#style: HTMLStyleElement | null = null;
	#assets: Map<string, string> | null = null;

	/** The chosen theme once the preference and the list are loaded; undefined while they are not. */
	get current(): AppTheme | null | undefined {
		if (!this.themes || !preferences.appearanceDoc.loaded) return undefined;
		return chosenAppTheme(this.themes, preferences.appearance.appTheme, safeMode.on);
	}

	/** Loads the list and reloads it when packs change; applies the cached tokens until then. Returns the cleanup. */
	start(hub: Pick<RealtimeHub, 'on' | 'onResynced'>): () => void {
		const cached = safeMode.on ? null : readCache();
		if (cached) this.#apply(cached);
		const load = () =>
			void getAppThemes()
				.then((themes) => (this.themes = themes))
				.catch(() => (this.themes ??= []));
		load();
		const offs = [hub.on('home.pack.updated', load), hub.onResynced(load)];
		return () => {
			offs.forEach((off) => off());
			this.#apply(null);
		};
	}

	/** Applies the chosen theme for the app's mode; call again when either changes. */
	update(dark: boolean): void {
		const theme = this.current;
		if (theme === undefined) return; // keep the cached tokens until the server's answer is here
		const next = theme ? appliedAppTheme(theme, dark) : null;
		writeCache(next);
		this.#apply(next);
	}

	#apply(next: AppliedAppTheme | null): void {
		const root = document.documentElement;
		for (const [name] of this.#properties) root.style.removeProperty(name);
		this.#properties = next?.properties ?? [];
		for (const [name, value] of this.#properties) root.style.setProperty(name, value);
		const fonts = next?.fonts ?? { body: false, heading: false, mono: false };
		for (const [key, on] of Object.entries(fonts)) {
			if (on) root.setAttribute(`data-app-font-${key}`, '');
			else root.removeAttribute(`data-app-font-${key}`);
		}
		if (next) root.dataset.appTheme = next.ref;
		else delete root.dataset.appTheme;
		preferences.forcedMode = next?.scheme ?? null;
		this.#fontFaces(next?.fontFaces ?? '');
		this.applied = next;
	}

	/**
	 * Tells the platform the app's background (`<meta name="theme-color">` in the browser, the system bars on Android):
	 * the root element's background color as it is painted now, once per change.
	 */
	syncThemeColor(bridge: Pick<NativeBridge, 'setThemeColor'>): void {
		const root = document.documentElement;
		const rgb = toRgb(getComputedStyle(root).backgroundColor);
		if (!rgb) return;
		const color = `#${rgb.map((c) => c.toString(16).padStart(2, '0')).join('')}`;
		const dark = root.classList.contains('dark');
		const key = `${color}/${dark}`;
		if (key === this.#themeColor) return;
		this.#themeColor = key;
		bridge.setThemeColor({ color, dark }).catch(() => {
			// An app without the method (older native build) keeps its bars.
		});
	}

	/** Pack fonts of the theme: `@font-face` rules with the asset URLs (blob: URLs in the native apps, D60). */
	#fontFaces(text: string): void {
		if (this.#assets) revokeAssets(this.#assets);
		this.#assets = null;
		this.#style?.remove();
		this.#style = null;
		if (!text) return;
		const style = document.createElement('style');
		style.dataset.appThemeFonts = '';
		document.head.append(style);
		this.#style = style;
		void loadAssets(assetPaths([text]), getConnection()).then((urls) => {
			if (this.#style !== style) return revokeAssets(urls);
			this.#assets = urls;
			style.textContent = replaceAssets(text, urls);
		});
	}
}

export const appTheme = new AppThemeState();
