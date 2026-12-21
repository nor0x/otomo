import { ApiError } from '#lib/api/errors.ts';
import { getSpeechSettings, readinessErrors, type SpeechSettings } from '#lib/api/speech.ts';

// The workspace's speech settings as the composer needs them (spec 29 §6.6): loaded once per session, reloaded after
// Settings → Speech saves, after a reconnect resync (D44), when they are older than a minute on a composer's mount,
// and when a transcription answers a readiness error.

const maxAge = 60_000;

class SpeechStatus {
	settings = $state<SpeechSettings | null>(null);
	#loadedAt = 0;
	#loading: Promise<void> | null = null;

	/** Voice input can be used: the settings are ready. */
	get ready(): boolean {
		return this.settings?.ready === true;
	}

	/** Loads the settings unless they are fresh; errors leave voice input hidden. */
	ensure(): Promise<void> {
		if (this.#loading) return this.#loading;
		if (this.settings && Date.now() - this.#loadedAt < maxAge) return Promise.resolve();
		this.#loading = getSpeechSettings()
			.then(({ settings }) => this.set(settings))
			.catch(() => {})
			.finally(() => (this.#loading = null));
		return this.#loading;
	}

	/** Forgets the settings; the next {@link ensure} reloads them. */
	invalidate(): void {
		this.#loadedAt = 0;
		if (this.settings) void this.ensure();
	}

	set(settings: SpeechSettings): void {
		this.settings = settings;
		this.#loadedAt = Date.now();
	}

	/** After a failed transcription: reload when the error says the settings changed. */
	noteError(error: unknown): void {
		if (
			error instanceof ApiError &&
			(readinessErrors as readonly string[]).includes(error.errorCode)
		)
			this.invalidate();
	}
}

export const speechStatus = new SpeechStatus();
