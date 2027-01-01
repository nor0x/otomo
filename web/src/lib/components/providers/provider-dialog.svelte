<script lang="ts">
	import { untrack } from 'svelte';
	import { Plus, X } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { useQueryClient } from '@tanstack/svelte-query';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		apiKeyOptional,
		createProvider,
		defaultBaseUrl,
		getProvider,
		mistralBaseUrl,
		mistralRegionOf,
		mistralRegions,
		providerKinds,
		queryKeys,
		requiresBaseUrl,
		testProvider,
		updateProvider,
		type MistralRegion,
		type ProviderConnection,
		type ProviderKind,
		type ProviderRequest,
		type ProviderTestResult
	} from '#lib/api/providers.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { kindIcons, kindLabel } from './provider-ui.ts';

	/** Adds a connection (`connection` null) or edits one (spec 04 §7). */
	let {
		open = $bindable(false),
		connection = null
	}: { open?: boolean; connection?: ProviderConnection | null } = $props();

	const queryClient = useQueryClient();

	interface HeaderRow {
		name: string;
		value: string;
	}

	// The connection being edited; set after the first save of a new connection ("Test connection" saves first).
	let current = $state<ProviderConnection | null>(null);
	let etag = $state('');
	let kind = $state<ProviderKind>('OpenAI');
	let name = $state('');
	let baseUrl = $state('');
	// Mistral picks a region instead of typing a URL; `baseUrl` is then only the custom URL (spec 33 §7).
	let region = $state<MistralRegion>('global');
	let apiKey = $state('');
	let removeKey = $state(false);
	let enabled = $state(true);
	let headers = $state<HeaderRow[]>([]);
	let replaceHeaders = $state(false);
	let fieldErrors = $state<Record<string, string[]>>({});
	let formError = $state('');
	let busy = $state<'save' | 'test' | null>(null);
	let testResult = $state<ProviderTestResult | null>(null);

	const editing = $derived(current !== null);
	const headersEditable = $derived(!editing || replaceHeaders || !current?.extraHeaderNames.length);

	$effect(() => {
		if (open) untrack(reset);
	});

	function reset() {
		current = connection;
		etag = '';
		kind = connection?.kind ?? 'OpenAI';
		name = connection?.name ?? t(kindLabel(kind));
		baseUrl = connection?.baseUrl ?? defaultBaseUrl(kind);
		region = mistralRegionOf(connection?.baseUrl);
		if (kind === 'Mistral' && region !== 'custom') baseUrl = '';
		apiKey = '';
		removeKey = false;
		enabled = connection?.enabled ?? true;
		headers = [];
		replaceHeaders = false;
		fieldErrors = {};
		formError = '';
		testResult = null;
		if (connection) void loadEtag(connection.id);
	}

	async function loadEtag(id: string) {
		try {
			const loaded = await getProvider(id);
			current = loaded.connection;
			etag = loaded.etag;
		} catch (error) {
			formError = error instanceof Error ? error.message : String(error);
		}
	}

	function selectKind(next: ProviderKind) {
		if (editing) return;
		// Keep a name or URL the user typed; replace the defaults of the previous kind.
		if (!name.trim() || name === t(kindLabel(kind))) name = t(kindLabel(next));
		if (!baseUrl.trim() || baseUrl === defaultBaseUrl(kind)) baseUrl = defaultBaseUrl(next);
		if (next === 'Mistral') region = 'global';
		kind = next;
	}

	function requestBody(): ProviderRequest {
		const sendHeaders = !editing || replaceHeaders;
		return {
			name: name.trim(),
			kind,
			baseUrl: (kind === 'Mistral' ? mistralBaseUrl(region, baseUrl) : baseUrl.trim()) || null,
			apiKey: removeKey ? '' : apiKey.trim() || null,
			extraHeaders: sendHeaders
				? Object.fromEntries(
						headers.filter((h) => h.name.trim()).map((h) => [h.name.trim(), h.value])
					)
				: null,
			enabled
		};
	}

	function showError(error: unknown) {
		if (!(error instanceof ApiError)) {
			formError = error instanceof Error ? error.message : String(error);
			return;
		}
		const errors: Record<string, string[]> = {};
		for (const [key, messages] of Object.entries(error.errors)) {
			errors[key.charAt(0).toLowerCase() + key.slice(1)] = messages;
		}
		if (['base_url_required', 'invalid_base_url'].includes(error.errorCode)) {
			errors.baseUrl = [error.message];
		} else if (error.errorCode === 'invalid_header') {
			errors.extraHeaders = [error.message];
		} else if (!Object.keys(errors).length) {
			formError = error.message;
		}
		fieldErrors = errors;
	}

	/** Creates or updates the connection; returns it, or null when the server refused. */
	async function save(): Promise<ProviderConnection | null> {
		fieldErrors = {};
		formError = '';
		try {
			const saved = current
				? await updateProvider(current.id, etag, requestBody())
				: await createProvider(requestBody());
			const reloaded = await getProvider(saved.id);
			current = reloaded.connection;
			etag = reloaded.etag;
			apiKey = '';
			removeKey = false;
			replaceHeaders = false;
			headers = [];
			await invalidate();
			return reloaded.connection;
		} catch (error) {
			showError(error);
			return null;
		}
	}

	async function invalidate() {
		await queryClient.invalidateQueries({ queryKey: queryKeys.providers });
		await queryClient.invalidateQueries({ queryKey: ['models'] });
	}

	async function onSave(event: SubmitEvent) {
		event.preventDefault();
		busy = 'save';
		try {
			if (await save()) {
				toast.success(t('providers.saved'));
				open = false;
			}
		} finally {
			busy = null;
		}
	}

	async function onTest() {
		busy = 'test';
		testResult = null;
		try {
			const saved = await save();
			if (!saved) return;
			testResult = await testProvider(saved.id);
			await invalidate();
		} catch (error) {
			showError(error);
		} finally {
			busy = null;
		}
	}

	const keyHint = $derived(
		current?.hasApiKey
			? t('providers.field.apiKey.keep', { hint: current.apiKeyHint ?? '' })
			: kind === 'Mistral'
				? t('providers.mistral.apiKeyHint')
				: apiKeyOptional(kind)
					? t('providers.field.apiKey.optional')
					: undefined
	);

	const regionHint = $derived(
		region === 'eu' || region === 'us'
			? t('providers.mistral.region.regionalHint')
			: region === 'custom'
				? t('providers.mistral.region.customHint')
				: undefined
	);
</script>

<Dialog
	bind:open
	title={editing ? t('providers.dialog.edit') : t('providers.dialog.add')}
	class="max-h-[80vh] overflow-y-auto"
>
	<form class="flex flex-col gap-5 p-5" onsubmit={onSave} data-testid="provider-dialog">
		<h2 class="text-base font-semibold">
			{editing ? t('providers.dialog.edit') : t('providers.dialog.add')}
		</h2>

		<fieldset class="flex flex-col gap-2" disabled={editing}>
			<legend class="mb-2 text-sm font-medium">{t('providers.field.kind')}</legend>
			<div class="grid grid-cols-2 gap-2 sm:grid-cols-3">
				{#each editing ? [kind] : providerKinds as option (option)}
					{@const Icon = kindIcons[option]}
					<label
						class={cn(
							'flex cursor-pointer items-center gap-2 rounded-md border px-3 py-2 text-sm transition-colors has-focus-visible:ring-2 has-focus-visible:ring-ring',
							kind === option ? 'border-primary bg-accent text-accent-foreground' : 'hover:bg-muted'
						)}
					>
						<input
							type="radio"
							name="provider-kind"
							class="sr-only"
							value={option}
							checked={kind === option}
							onchange={() => selectKind(option)}
						/>
						<Icon class="size-4 shrink-0" />
						{t(kindLabel(option))}
					</label>
				{/each}
			</div>
		</fieldset>

		<FormField
			id="provider-name"
			label={t('providers.field.name')}
			bind:value={name}
			required
			maxlength={100}
			errors={fieldErrors.name}
		/>

		{#if kind === 'Mistral'}
			<fieldset class="flex flex-col gap-2" data-testid="mistral-region">
				<legend class="mb-2 text-sm font-medium">{t('providers.field.region')}</legend>
				<div class="grid grid-cols-2 gap-2 sm:grid-cols-4">
					{#each mistralRegions as option (option)}
						<label
							class={cn(
								'flex cursor-pointer items-center justify-center rounded-md border px-3 py-2 text-sm transition-colors has-focus-visible:ring-2 has-focus-visible:ring-ring',
								region === option
									? 'border-primary bg-accent text-accent-foreground'
									: 'hover:bg-muted'
							)}
						>
							<input
								type="radio"
								name="mistral-region"
								class="sr-only"
								value={option}
								checked={region === option}
								onchange={() => (region = option)}
							/>
							{t(`providers.mistral.region.${option}`)}
						</label>
					{/each}
				</div>
				{#if regionHint}
					<p class="text-xs text-muted-foreground" data-testid="mistral-region-hint">
						{regionHint}
					</p>
				{/if}
			</fieldset>
		{/if}

		{#if kind !== 'Mistral' || region === 'custom'}
			<FormField
				id="provider-base-url"
				label={t('providers.field.baseUrl')}
				type="url"
				bind:value={baseUrl}
				required={requiresBaseUrl(kind) || kind === 'Mistral'}
				placeholder={defaultBaseUrl(kind) || 'https://'}
				hint={requiresBaseUrl(kind) || kind === 'Mistral'
					? undefined
					: t('providers.field.baseUrl.optional')}
				errors={fieldErrors.baseUrl}
			/>
		{:else if fieldErrors.baseUrl}
			<p class="text-xs text-destructive">{fieldErrors.baseUrl.join(' ')}</p>
		{/if}

		<div class="flex flex-col gap-2">
			<FormField
				id="provider-api-key"
				label={t('providers.field.apiKey')}
				type="password"
				autocomplete="off"
				bind:value={apiKey}
				disabled={removeKey}
				required={!editing && !apiKeyOptional(kind)}
				hint={keyHint}
				errors={fieldErrors.apiKey}
			/>
			{#if current?.hasApiKey}
				<label class="flex items-center gap-2 text-sm">
					<input type="checkbox" class="accent-primary" bind:checked={removeKey} />
					{t('providers.field.apiKey.remove')}
				</label>
			{/if}
		</div>

		<fieldset class="flex flex-col gap-2">
			<legend class="mb-2 text-sm font-medium">{t('providers.field.headers')}</legend>
			{#if !headersEditable && current}
				<p class="text-xs text-muted-foreground">
					{t('providers.field.headers.stored', { names: current.extraHeaderNames.join(', ') })}
				</p>
				<Button
					variant="outline"
					size="sm"
					class="self-start"
					onclick={() => (replaceHeaders = true)}
				>
					{t('providers.field.headers.replace')}
				</Button>
			{:else}
				{#each headers as header, index (index)}
					<div class="flex gap-2">
						<Input
							aria-label={t('providers.field.headers.name')}
							placeholder={t('providers.field.headers.name')}
							bind:value={header.name}
						/>
						<Input
							aria-label={t('providers.field.headers.value')}
							placeholder={t('providers.field.headers.value')}
							type="password"
							autocomplete="off"
							bind:value={header.value}
						/>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('providers.field.headers.remove')}
							onclick={() => headers.splice(index, 1)}
						>
							<X />
						</Button>
					</div>
				{/each}
				<Button
					variant="outline"
					size="sm"
					class="self-start"
					onclick={() => headers.push({ name: '', value: '' })}
				>
					<Plus />
					{t('providers.field.headers.add')}
				</Button>
			{/if}
			{#if fieldErrors.extraHeaders}
				<p class="text-xs text-destructive">{fieldErrors.extraHeaders.join(' ')}</p>
			{/if}
		</fieldset>

		<div class="flex items-center gap-2">
			<input id="provider-enabled" type="checkbox" class="accent-primary" bind:checked={enabled} />
			<Label for="provider-enabled">{t('providers.field.enabled')}</Label>
		</div>

		{#if formError}
			<p role="alert" class="rounded-md bg-destructive/10 p-3 text-sm text-destructive">
				{formError}
			</p>
		{/if}

		{#if testResult}
			<p
				role="status"
				data-testid="provider-test-result"
				data-ok={testResult.ok}
				class={cn(
					'rounded-md p-3 text-sm',
					testResult.ok ? 'bg-status-ok/10 text-status-ok' : 'bg-destructive/10 text-destructive'
				)}
			>
				{testResult.ok
					? t('providers.test.ok', { ms: testResult.latencyMs, count: testResult.modelsFound })
					: t('providers.test.failed', { error: testResult.error ?? '' })}
			</p>
		{/if}

		<div class="flex flex-wrap justify-end gap-2">
			<Button variant="ghost" onclick={() => (open = false)}>{t('providers.cancel')}</Button>
			<Button variant="outline" disabled={busy !== null} onclick={onTest}>
				{busy === 'test' ? t('providers.testing') : t('providers.test')}
			</Button>
			<Button type="submit" disabled={busy !== null}>{t('providers.save')}</Button>
		</div>
	</form>
</Dialog>
