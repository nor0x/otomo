import { beforeEach, describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { ProviderConnection, ProviderRequest } from '#lib/api/providers.ts';
import QueryHost from '#lib/testing/query-host.svelte';
import ProviderDialog from './provider-dialog.svelte';

// The provider dialog's Mistral region choice (spec 33 §7, MI-04) against a fake server.

/** A made-up key; the fake server never checks it. */
const fakeKey = 'not-a-real-key';

const server = vi.hoisted(() => ({
	creates: [] as ProviderRequest[],
	updates: [] as { id: string; body: ProviderRequest }[],
	stored: null as ProviderConnection | null
}));

const stored = (body: Partial<ProviderConnection>): ProviderConnection =>
	({
		id: 'p1',
		name: 'Mistral',
		kind: 'Mistral',
		baseUrl: null,
		hasApiKey: true,
		apiKeyHint: 'abcd',
		extraHeaderNames: [],
		enabled: true,
		lastTestedAt: null,
		lastTestError: null,
		modelCount: 0,
		...body
	}) as ProviderConnection;

vi.mock('#lib/api/providers.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/providers.ts')>();
	return {
		...original,
		createProvider: (body: ProviderRequest) => {
			server.creates.push(body);
			server.stored = stored({ name: body.name, kind: body.kind, baseUrl: body.baseUrl ?? null });
			return Promise.resolve(server.stored);
		},
		updateProvider: (id: string, _etag: string, body: ProviderRequest) => {
			server.updates.push({ id, body });
			server.stored = stored({ ...server.stored, baseUrl: body.baseUrl ?? null });
			return Promise.resolve(server.stored);
		},
		getProvider: () => Promise.resolve({ connection: server.stored!, etag: '"1"' })
	};
});

beforeEach(() => {
	server.creates = [];
	server.updates = [];
	server.stored = null;
});

const show = (connection: ProviderConnection | null = null) =>
	render(QueryHost, {
		props: { component: ProviderDialog as never, props: { open: true, connection } }
	});

const dialog = () => page.getByTestId('provider-dialog');

async function pickMistral() {
	await dialog().getByText('Mistral', { exact: true }).click();
	await expect.element(dialog().getByRole('radio', { name: 'Mistral' })).toBeChecked();
}

describe('provider dialog: Mistral', () => {
	it('uses the global endpoint by default and explains the API allowance', async () => {
		await show();
		await pickMistral();

		await expect.element(dialog().getByRole('radio', { name: 'Global' })).toBeChecked();
		await expect.element(dialog().getByLabelText('Base URL')).not.toBeInTheDocument();
		await expect.element(dialog().getByText(/draw on its API allowance first/)).toBeVisible();

		await dialog().getByLabelText('API key').fill(fakeKey);
		await dialog().getByRole('button', { name: 'Save' }).click();
		await vi.waitFor(() => expect(server.creates).toHaveLength(1));
		expect(server.creates[0]).toMatchObject({
			name: 'Mistral',
			kind: 'Mistral',
			baseUrl: null,
			apiKey: fakeKey
		});
	});

	it('sends the EU endpoint and warns that regions cost more', async () => {
		await show();
		await pickMistral();

		await dialog().getByText('EU', { exact: true }).click();
		await expect
			.element(dialog().getByTestId('mistral-region-hint'))
			.toHaveTextContent('Costs 10% more; only models hosted there.');
		await dialog().getByLabelText('API key').fill(fakeKey);
		await dialog().getByRole('button', { name: 'Save' }).click();

		await vi.waitFor(() => expect(server.creates).toHaveLength(1));
		expect(server.creates[0].baseUrl).toBe('https://api.eu.mistral.ai/v1');
	});

	it('asks for a URL with a custom endpoint', async () => {
		await show();
		await pickMistral();

		await dialog().getByText('Custom URL', { exact: true }).click();
		const url = dialog().getByLabelText('Base URL');
		await expect.element(url).toBeRequired();
		await url.fill('https://llm-proxy.example.com/v1');
		await dialog().getByLabelText('API key').fill(fakeKey);
		await dialog().getByRole('button', { name: 'Save' }).click();

		await vi.waitFor(() => expect(server.creates).toHaveLength(1));
		expect(server.creates[0].baseUrl).toBe('https://llm-proxy.example.com/v1');
	});

	it('shows the stored region when editing and can switch back to global', async () => {
		server.stored = stored({ baseUrl: 'https://api.us.mistral.ai/v1' });
		await show(server.stored);

		await expect.element(dialog().getByRole('radio', { name: 'US' })).toBeChecked();
		await expect.element(dialog().getByLabelText('Base URL')).not.toBeInTheDocument();
		await expect.element(dialog().getByText(/Stored key abcd/)).toBeVisible();

		await dialog().getByText('Global', { exact: true }).click();
		await dialog().getByRole('button', { name: 'Save' }).click();
		await vi.waitFor(() => expect(server.updates).toHaveLength(1));
		expect(server.updates[0].body).toMatchObject({ kind: 'Mistral', baseUrl: null, apiKey: null });
	});

	it('keeps a custom URL when editing', async () => {
		server.stored = stored({ baseUrl: 'https://llm-proxy.example.com/v1' });
		await show(server.stored);

		await expect.element(dialog().getByRole('radio', { name: 'Custom URL' })).toBeChecked();
		await expect
			.element(dialog().getByLabelText('Base URL'))
			.toHaveValue('https://llm-proxy.example.com/v1');
	});
});
