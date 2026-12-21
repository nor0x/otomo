import { api, postForm, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// Speech to text (spec 29 §5.2): the workspace's settings, local Whisper models and transcriptions.

export type SpeechMode = Schemas['SpeechMode'];
export type SpeechSettings = Schemas['SpeechSettingsDto'];
export type SpeechSettingsRequest = Schemas['SpeechSettingsRequest'];
export type LocalSpeechModel = Schemas['LocalSpeechModelDto'];
export type Transcription = Schemas['TranscriptionDto'];

export const speechQueryKeys = {
	settings: ['speech', 'settings'] as const,
	models: ['speech', 'models'] as const
};

/** Error codes that mean the settings changed or are not ready (spec 29 §5.2): the composer reloads them. */
export const readinessErrors = [
	'speech_off',
	'speech_model_missing',
	'speech_local_unavailable',
	'speech_not_supported',
	'provider_disabled'
] as const;

/** Provider kinds with transcription (spec 29 §5.3); `Fake` exists only on test servers. */
export const speechProviderKinds: Schemas['ProviderKind'][] = [
	'OpenAI',
	'OpenAICompatible',
	'Fake'
];

/** Model IDs Settings → Speech suggests for a kind (spec 29 §7.2); any ID is accepted. */
export const suggestedSpeechModels: Partial<Record<Schemas['ProviderKind'], string[]>> = {
	OpenAI: ['gpt-4o-mini-transcribe', 'gpt-4o-transcribe', 'whisper-1'],
	OpenAICompatible: ['whisper-large-v3-turbo', 'whisper-1'],
	Fake: ['whisper']
};

export async function getSpeechSettings(): Promise<{ settings: SpeechSettings; etag: string }> {
	const result = await api.GET('/api/speech/settings');
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { settings: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

export async function saveSpeechSettings(
	etag: string,
	body: SpeechSettingsRequest
): Promise<{ settings: SpeechSettings; etag: string }> {
	const result = await api.PUT('/api/speech/settings', { headers: { 'If-Match': etag }, body });
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { settings: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

export function listSpeechModels(): Promise<LocalSpeechModel[]> {
	return unwrap(api.GET('/api/speech/models'));
}

export function downloadSpeechModel(id: string): Promise<LocalSpeechModel> {
	return unwrap(api.POST('/api/speech/models/{id}/download', { params: { path: { id } } }));
}

export async function deleteSpeechModel(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/speech/models/{id}', { params: { path: { id } } }));
}

/** Sends one recording (WAV, 16 kHz mono 16-bit, spec 29 §5.1) and returns its transcript. */
export function transcribe(
	wav: Blob,
	options: { language?: string | null; signal?: AbortSignal } = {}
): Promise<Transcription> {
	const form = new FormData();
	form.append('audio', wav, 'recording.wav');
	if (options.language) form.append('language', options.language);
	return postForm<Transcription>('/api/speech/transcriptions', form, options.signal);
}
