import { beforeEach, describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { ApiError } from '#lib/api/errors.ts';
import type { ProviderConnection } from '#lib/api/providers.ts';
import type { LocalSpeechModel, SpeechSettings, SpeechSettingsRequest } from '#lib/api/speech.ts';
import QueryHost from '#lib/testing/query-host.svelte';
import SpeechSettingsView from './speech-settings.svelte';

// Settings → Speech (spec 29 §7.2, SP-08) against a fake server.

const server = vi.hoisted(() => ({
	settings: null as unknown as SpeechSettings,
	etag: '"1"',
	models: [] as LocalSpeechModel[],
	providers: [] as ProviderConnection[],
	saves: [] as { etag: string; body: SpeechSettingsRequest }[],
	downloads: [] as string[],
	deletes: [] as string[],
	conflict: false
}));

vi.mock('#lib/api/speech.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/speech.ts')>();
	return {
		...original,
		getSpeechSettings: () =>
			Promise.resolve({ settings: structuredClone(server.settings), etag: server.etag }),
		saveSpeechSettings: (etag: string, body: SpeechSettingsRequest) => {
			server.saves.push({ etag, body });
			if (server.conflict) {
				server.conflict = false;
				server.etag = '"2"';
				return Promise.reject(
					new ApiError({ status: 412, errorCode: 'concurrency_conflict', title: 'Changed' })
				);
			}
			server.settings = {
				...server.settings,
				mode: body.mode,
				localModel: body.localModel ?? server.settings.localModel,
				hostedModel: body.hostedModel,
				language: body.language,
				ready: body.mode !== 'Off' && server.models.some((m) => m.state === 'Ready'),
				notReadyReason: null,
				notReadyMessage: null
			};
			server.etag = `"${server.saves.length + 10}"`;
			return Promise.resolve({ settings: structuredClone(server.settings), etag: server.etag });
		},
		listSpeechModels: () => Promise.resolve(structuredClone(server.models)),
		downloadSpeechModel: (id: string) => {
			server.downloads.push(id);
			server.models = server.models.map((m) =>
				m.id === id ? { ...m, state: 'Downloading', downloadedBytes: m.sizeBytes / 2 } : m
			);
			return Promise.resolve(server.models.find((m) => m.id === id)!);
		},
		deleteSpeechModel: (id: string) => {
			server.deletes.push(id);
			server.models = server.models.map((m) =>
				m.id === id ? { ...m, state: 'NotDownloaded', downloadedBytes: 0 } : m
			);
			return Promise.resolve();
		}
	};
});

vi.mock('#lib/api/providers.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/providers.ts')>();
	return {
		...original,
		listProviders: () => Promise.resolve(structuredClone(server.providers)),
		listModels: () => Promise.resolve([])
	};
});

const model = (
	id: string,
	state: LocalSpeechModel['state'] = 'NotDownloaded'
): LocalSpeechModel => ({
	id,
	fileName: `ggml-${id}.bin`,
	sizeBytes: 100_000_000,
	state,
	downloadedBytes: state === 'Ready' ? 100_000_000 : 0,
	error: null
});

const connection = (id: string, name: string, kind: ProviderConnection['kind']) =>
	({ id, name, kind, enabled: true }) as ProviderConnection;

beforeEach(() => {
	server.settings = {
		mode: 'Off',
		localModel: 'base',
		hostedModel: null,
		language: null,
		ready: false,
		notReadyReason: 'speech_off',
		notReadyMessage: 'Voice input is off.',
		localAvailable: true,
		maxAudioSeconds: 300
	};
	server.etag = '"1"';
	server.models = [model('tiny'), model('base', 'Ready')];
	server.providers = [
		connection('c1', 'Anthropic', 'Anthropic'),
		connection('c2', 'OpenAI', 'OpenAI')
	];
	server.saves = [];
	server.downloads = [];
	server.deletes = [];
	server.conflict = false;
});

const show = () =>
	render(QueryHost, { props: { component: SpeechSettingsView as never, props: {} } });

describe('speech settings', () => {
	it('turns on local voice input with a downloaded model', async () => {
		await show();
		await expect.element(page.getByTestId('speech-status')).toHaveTextContent('Voice input is off');
		await expect.element(page.getByTestId('speech-save')).toBeDisabled();

		await page.getByTestId('speech-mode-Local').click();
		await expect.element(page.getByText(/Audio stays on this server\./)).toBeVisible();
		const base = page.getByTestId('speech-model').filter({ hasText: 'base' });
		await expect.element(base).toHaveAttribute('data-state', 'Ready');
		await expect.element(base.getByRole('radio')).toBeChecked();
		await expect.element(page.getByTestId('speech-status')).toHaveTextContent('Unsaved changes');

		await page.getByTestId('speech-save').click();
		await vi.waitFor(() => expect(server.saves).toHaveLength(1));
		expect(server.saves[0]).toEqual({
			etag: '"1"',
			body: { mode: 'Local', localModel: 'base', hostedModel: null, language: null }
		});
		await expect
			.element(page.getByTestId('speech-status'))
			.toHaveTextContent('Voice input is ready');
		await expect.element(page.getByTestId('speech-try')).toBeVisible();
	});

	it('downloads and deletes models', async () => {
		server.settings.mode = 'Local';
		await show();
		const tiny = page.getByTestId('speech-model').filter({ hasText: 'tiny' });
		await tiny.getByTestId('speech-model-download').click();
		await expect.element(tiny).toHaveAttribute('data-state', 'Downloading');
		await expect.element(tiny.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '50');
		expect(server.downloads).toEqual(['tiny']);

		await page.getByRole('button', { name: 'Delete base' }).click();
		await vi.waitFor(() => expect(server.deletes).toEqual(['base']));
		await expect
			.element(page.getByTestId('speech-model').filter({ hasText: 'base' }))
			.toHaveAttribute('data-state', 'NotDownloaded');
	});

	it('offers only connections that can transcribe, with model suggestions', async () => {
		await show();
		await page.getByTestId('speech-mode-Hosted').click();
		await expect.element(page.getByText(/Audio is sent to the provider\./)).toBeVisible();
		const select = page.getByTestId('speech-connection');
		await expect.element(select).toHaveValue('c2');
		expect(select.element().textContent).not.toContain('Anthropic');
		const options = [...document.querySelectorAll('#speech-hosted-suggestions option')].map(
			(o) => (o as HTMLOptionElement).value
		);
		expect(options).toContain('gpt-4o-mini-transcribe');

		await page.getByTestId('speech-hosted-model').fill('whisper-1');
		await page.getByTestId('speech-language').selectOptions('de');
		await page.getByTestId('speech-save').click();
		await vi.waitFor(() => expect(server.saves).toHaveLength(1));
		expect(server.saves[0].body).toEqual({
			mode: 'Hosted',
			localModel: 'base',
			hostedModel: { connectionId: 'c2', modelId: 'whisper-1' },
			language: 'de'
		});
	});

	it('links to Model providers when no connection can transcribe', async () => {
		server.providers = [connection('c1', 'Anthropic', 'Anthropic')];
		await show();
		await page.getByTestId('speech-mode-Hosted').click();
		await expect
			.element(page.getByRole('link', { name: 'Add one in Model providers' }))
			.toHaveAttribute('href', '/settings/providers');
	});

	it('shows why it is not ready and that the engine is missing', async () => {
		server.settings = {
			...server.settings,
			mode: 'Local',
			localModel: 'tiny',
			localAvailable: false,
			notReadyReason: 'speech_local_unavailable',
			notReadyMessage: 'Whisper cannot run on this server.'
		};
		await show();
		await expect.element(page.getByTestId('speech-local-unavailable')).toBeVisible();
		await expect
			.element(page.getByTestId('speech-status'))
			.toHaveTextContent('Whisper cannot run on this server.');
		await expect.element(page.getByTestId('speech-try')).not.toBeInTheDocument();
	});

	it('reloads after a conflicting save', async () => {
		server.conflict = true;
		await show();
		await page.getByTestId('speech-mode-Local').click();
		await page.getByTestId('speech-save').click();
		await expect.element(page.getByText(/changed elsewhere/)).toBeVisible();
		// The reloaded settings replace the form.
		await expect
			.element(page.getByTestId('speech-mode-Off'))
			.toHaveAttribute('aria-checked', 'true');
	});
});
