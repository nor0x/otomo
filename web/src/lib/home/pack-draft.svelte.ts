import {
	getPack,
	listPacks,
	localPackKey,
	readPackFile,
	validatePack,
	writePackFiles,
	type Pack,
	type PackFileChange,
	type PackValidation
} from '#lib/api/home-packs.ts';

// The editor's draft of the local pack (spec 26 §6.4): the saved files it has read, the unsaved changes the visual and
// code editors make, validation of the whole draft, and saving it as one new version with a change note.

/** Text files the editors open; anything else in the pack (images, fonts) is only uploaded or deleted. */
export const textFile = (path: string) => /\.(json|liquid|css|js|html|svg|md|txt)$/i.test(path);

export class PackDraft {
	pack = $state<Pack | null>(null);
	/** Unsaved changes: text, `{ base64 }` for uploads, null to delete. */
	changes = $state<Record<string, PackFileChange>>({});
	validation = $state<PackValidation | null>(null);
	saving = $state(false);
	/** The saved text of files read so far, by path (version of {@link pack}). */
	saved = $state<Record<string, string>>({});
	#etag = '';
	#validating = 0;

	/** Loads the local pack. */
	async load(): Promise<void> {
		const local = (await listPacks()).find((p) => p.key === localPackKey);
		if (!local) throw new Error('The workspace has no local pack.');
		await this.#reload(local.id);
	}

	async #reload(id: string): Promise<void> {
		const { pack, etag } = await getPack(id);
		if (this.pack?.currentVersion !== pack.currentVersion) this.saved = {};
		this.pack = pack;
		this.#etag = etag;
	}

	get id(): string {
		return this.pack?.id ?? '';
	}

	get dirty(): boolean {
		return Object.keys(this.changes).length > 0;
	}

	/** The pack's files as the draft has them: saved ones not deleted, then new ones. */
	get paths(): string[] {
		const saved = (this.pack?.files ?? []).map((f) => f.path);
		const added = Object.keys(this.changes).filter((p) => !saved.includes(p));
		return [...saved, ...added].filter((p) => this.changes[p] !== null).sort();
	}

	has(path: string): boolean {
		return this.paths.includes(path);
	}

	/** The draft's text of a file once read (undefined before); a deleted file is undefined. */
	text(path: string): string | undefined {
		if (path in this.changes) {
			const change = this.changes[path];
			return typeof change === 'string' ? change : undefined;
		}
		return this.saved[path];
	}

	/** Reads a saved file (once) and returns the draft's text of it. */
	async read(path: string): Promise<string | undefined> {
		if (!(path in this.changes) && !(path in this.saved) && this.pack) {
			const saved = this.pack.files.some((f) => f.path === path);
			if (!saved) return undefined;
			const version = this.pack.currentVersion;
			const text = await readPackFile(this.pack.id, version, path);
			if (this.pack.currentVersion === version) this.saved[path] = text;
			return text;
		}
		return this.text(path);
	}

	/** Changes a file; text equal to the saved file drops the change. */
	set(path: string, text: string): void {
		if (this.saved[path] === text) delete this.changes[path];
		else this.changes[path] = text;
	}

	upload(path: string, base64: string): void {
		this.changes[path] = { base64 };
	}

	remove(path: string): void {
		if (this.pack?.files.some((f) => f.path === path)) this.changes[path] = null;
		else delete this.changes[path];
	}

	discard(): void {
		this.changes = {};
		this.validation = null;
	}

	/** Validates the whole pack with the changes; a newer call wins. */
	async validate(): Promise<PackValidation | null> {
		if (!this.pack) return null;
		const call = ++this.#validating;
		const result = await validatePack(this.pack.id, $state.snapshot(this.changes));
		if (call === this.#validating) this.validation = result;
		return result;
	}

	/** Saves the changes as a new version; the draft is clean afterwards. */
	async save(changeNote: string | null): Promise<number> {
		if (!this.pack) throw new Error('The pack is not loaded.');
		this.saving = true;
		try {
			const changes = $state.snapshot(this.changes);
			const { result } = await writePackFiles(this.pack.id, changes, changeNote, this.#etag);
			// The written text is the saved text now.
			const saved: Record<string, string> = {};
			for (const [path, change] of Object.entries(changes)) {
				if (typeof change === 'string') saved[path] = change;
			}
			await this.#reload(this.pack.id);
			this.saved = { ...this.saved, ...saved };
			this.changes = {};
			this.validation = null;
			return result.version;
		} finally {
			this.saving = false;
		}
	}

	/** Loads the pack again (after a restore or a change elsewhere); unsaved changes stay. */
	refresh(): Promise<void> {
		return this.pack ? this.#reload(this.pack.id) : this.load();
	}
}
