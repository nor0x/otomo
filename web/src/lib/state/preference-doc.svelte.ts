import { ApiError } from '#lib/api/errors.ts';
import {
	getPreference,
	putPreference,
	type PreferenceKey,
	type PreferenceWithEtag
} from '#lib/api/preferences.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';

/** What a preference document needs from the server; tests pass fakes. */
export interface PreferenceApi {
	get<T>(key: PreferenceKey): Promise<PreferenceWithEtag<T>>;
	put<T>(key: PreferenceKey, etag: string, value: T): Promise<PreferenceWithEtag<T>>;
}

const defaultApi: PreferenceApi = { get: getPreference, put: putPreference };

/** A change not yet confirmed by the server. */
interface PendingChange<T> {
	mutate: (current: T) => T;
	/** Set when a save that carried it was refused. */
	failure?: Error;
}

/**
 * One user preference document kept in step with the server (spec 20 ST-02/ST-03). It keeps the server's last copy
 * (`base`, with its ETag) and the changes not confirmed yet; what it shows is those changes applied over the base, at
 * once. Saves go one after another and each sends every change made so far, so a save never sends an older document
 * than the one shown. A conflict (another client saved first) loads the server's copy and applies the changes again
 * on top. `preferences.updated` events and reconnects reload it, so every open client follows.
 */
export class PreferenceDoc<T extends object> {
	value = $state() as T;
	loaded = $state(false);
	isDefault = $state(true);
	/** The last save error, for a toast; cleared by the next successful save. */
	error = $state<string | null>(null);

	readonly key: PreferenceKey;
	readonly #api: PreferenceApi;
	readonly #normalize: (value: unknown) => T;
	#base: T;
	#etag = '"0"';
	#changes: PendingChange<T>[] = [];
	#queue: Promise<void> = Promise.resolve();
	#version = 0;
	#reloadAfterSaves = false;

	constructor(
		key: PreferenceKey,
		normalize: (value: unknown) => T,
		api: PreferenceApi = defaultApi
	) {
		this.key = key;
		this.#normalize = normalize;
		this.#api = api;
		this.#base = normalize(undefined);
		this.value = this.#base;
	}

	/** Loads the document from the server; changes made meanwhile win. */
	async load(): Promise<void> {
		if (this.#changes.length > 0) {
			this.#reloadAfterSaves = true;
			return;
		}
		const version = this.#version;
		try {
			const result = await this.#api.get<unknown>(this.key);
			if (version !== this.#version || this.#changes.length > 0) return;
			this.#accept(result);
		} catch {
			// Offline or signed out: keep what is shown; the next event or reconnect loads again.
		}
	}

	/** Changes the document now and saves it. `mutate` must be pure: it runs again after a conflict. */
	change(mutate: (current: T) => T): Promise<void> {
		const change: PendingChange<T> = { mutate };
		this.#changes.push(change);
		this.#version++;
		this.#show();
		const job = this.#queue.then(() => this.#save(change));
		this.#queue = job.catch(() => {});
		return job.finally(() => {
			if (this.#changes.length === 0 && this.#reloadAfterSaves) {
				this.#reloadAfterSaves = false;
				void this.load();
			}
		});
	}

	/** Follows `preferences.updated` for this key and reloads after reconnects. Returns the cleanup. */
	follow(hub: Pick<RealtimeHub, 'on' | 'onResynced'>): () => void {
		const offs = [
			hub.on<{ key?: string }>('preferences.updated', (event) => {
				if (event.data?.key === this.key) void this.load();
			}),
			hub.onResynced(() => void this.load())
		];
		return () => offs.forEach((off) => off());
	}

	async #save(change: PendingChange<T>): Promise<void> {
		if (change.failure) throw change.failure;
		// An earlier save already carried this change.
		if (!this.#changes.includes(change)) return;
		const sent = [...this.#changes];
		let failure: unknown;
		try {
			this.#confirm(sent, await this.#api.put(this.key, this.#etag, this.#draft()));
			return;
		} catch (e) {
			failure = e;
		}
		if (failure instanceof ApiError && failure.status === 412) {
			// Another client saved first: apply the changes on top of its document and try once more.
			try {
				const fresh = await this.#api.get<unknown>(this.key);
				this.#base = this.#normalize(fresh.value);
				this.#etag = fresh.etag;
				this.#show();
				this.#confirm(sent, await this.#api.put(this.key, this.#etag, this.#draft()));
				return;
			} catch (retry) {
				failure = retry;
			}
		}
		this.error = failure instanceof ApiError ? (failure.detail ?? failure.title) : String(failure);
		// The server refused these changes: drop them and show what the server has.
		const error = failure instanceof Error ? failure : new Error(String(failure));
		for (const refused of sent) refused.failure = error;
		this.#changes = this.#changes.filter((c) => !sent.includes(c));
		this.#show();
		this.#reloadAfterSaves = true;
		throw error;
	}

	/** The base with every pending change applied, as a plain copy. */
	#draft(): T {
		let draft = this.#snapshot(this.#base);
		for (const change of this.#changes) draft = this.#normalize(change.mutate(draft));
		return draft;
	}

	#show(): void {
		this.value = this.#draft();
	}

	#confirm(sent: PendingChange<T>[], result: PreferenceWithEtag<unknown>): void {
		this.#changes = this.#changes.filter((c) => !sent.includes(c));
		this.#accept(result);
		this.error = null;
	}

	/** A plain copy of a document (the documents are JSON, so the snapshot is the same type). */
	#snapshot(value: T): T {
		const copy: unknown = $state.snapshot(value);
		return copy as T;
	}

	#accept(result: PreferenceWithEtag<unknown>): void {
		this.#etag = result.etag;
		this.#base = this.#normalize(result.value);
		this.isDefault = result.isDefault;
		this.loaded = true;
		// Changes made while the request was out stay on top of the server's copy.
		this.#show();
	}

	/** Test hook: the ETag the next save sends. */
	get etag(): string {
		return this.#etag;
	}
}
