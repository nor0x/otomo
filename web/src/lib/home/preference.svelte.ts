import { PreferenceDoc, type PreferenceApi } from '#lib/state/preference-doc.svelte.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';
import { normalizeHomePreference, type HomePreference } from './design.ts';

/** The `home` preference (spec 26 §4.6): the chosen design, the phone design and kiosk options. */
class HomePreferenceState {
	readonly doc: PreferenceDoc<HomePreference>;

	constructor(api?: PreferenceApi) {
		this.doc = new PreferenceDoc('home', normalizeHomePreference, api);
	}

	get value(): HomePreference {
		return this.doc.value;
	}

	get loaded(): boolean {
		return this.doc.loaded;
	}

	/** Shows `ref` on the home page (`null`: Room). */
	setDesign(ref: string | null): Promise<void> {
		return this.doc.change((home) => ({ ...home, designId: ref }));
	}

	/** Shows `ref` on phones only (`null`: the same design as other devices). */
	setPhoneDesign(ref: string | null): Promise<void> {
		return this.doc.change((home) => ({ ...home, phoneDesignId: ref }));
	}

	/** Loads the document and follows `preferences.updated`; returns the cleanup. */
	start(hub: Pick<RealtimeHub, 'on' | 'onResynced'>): () => void {
		const off = this.doc.follow(hub);
		void this.doc.load();
		return off;
	}
}

export const homePreference = new HomePreferenceState();
