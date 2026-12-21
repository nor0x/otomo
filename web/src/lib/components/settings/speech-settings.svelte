<script lang="ts">
	import { CircleCheck, Download, LoaderCircle, TriangleAlert, Trash2, X } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import { listModels, listProviders, queryKeys as providerQueryKeys } from '#lib/api/providers.ts';
	import { formatBytes } from '#lib/api/sandboxes.ts';
	import {
		deleteSpeechModel,
		downloadSpeechModel,
		getSpeechSettings,
		listSpeechModels,
		saveSpeechSettings,
		speechProviderKinds,
		speechQueryKeys,
		suggestedSpeechModels,
		type LocalSpeechModel,
		type SpeechMode,
		type SpeechSettings
	} from '#lib/api/speech.ts';
	import DictationButton from '#lib/components/chat/dictation-button.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { getLocale } from '#lib/i18n/locale.ts';
	import { speechStatus } from '#lib/speech/speech-status.svelte.ts';
	import { cn } from '#lib/utils.ts';

	// Settings → Speech (spec 29 §7.2, SP-08): where voice input is transcribed — off, on this server with a downloaded
	// Whisper model, or by a provider connection — the language hint, a status line, Save (with the workspace ETag; a
	// 412 reloads) and Try it.

	const segment = 'rounded-md border px-3 py-1.5 text-sm transition-colors';
	const selected = 'border-primary bg-accent text-accent-foreground';

	const queryClient = useQueryClient();
	const settings = createQuery(() => ({
		queryKey: speechQueryKeys.settings,
		queryFn: getSpeechSettings
	}));
	const models = createQuery(() => ({
		queryKey: speechQueryKeys.models,
		queryFn: listSpeechModels,
		// While a download runs, its progress is polled (spec 29 §6.3).
		refetchInterval: (query) =>
			query.state.data?.some((m) => m.state === 'Downloading') ? 1000 : false
	}));
	const providers = createQuery(() => ({
		queryKey: providerQueryKeys.providers,
		queryFn: listProviders
	}));
	const connections = $derived(
		(providers.data ?? []).filter((c) => speechProviderKinds.includes(c.kind))
	);

	const modes: { value: SpeechMode; label: MessageKey; help: MessageKey }[] = [
		{ value: 'Off', label: 'settings.speech.mode.off', help: 'settings.speech.mode.off.help' },
		{
			value: 'Local',
			label: 'settings.speech.mode.local',
			help: 'settings.speech.mode.local.help'
		},
		{
			value: 'Hosted',
			label: 'settings.speech.mode.hosted',
			help: 'settings.speech.mode.hosted.help'
		}
	];

	/** The UI's languages first, then widely spoken ones Whisper knows (spec 29 §7.2). */
	const languageCodes = [
		...new Set([
			getLocale(),
			'en',
			'zh',
			'hi',
			'es',
			'fr',
			'ar',
			'bn',
			'pt',
			'ru',
			'ur',
			'id',
			'de',
			'ja',
			'mr',
			'te',
			'tr',
			'ta',
			'vi',
			'ko',
			'it'
		])
	];
	const languageNames = new Intl.DisplayNames([getLocale()], { type: 'language' });

	// The form, loaded from the settings when their ETag changes.
	let mode = $state<SpeechMode>('Off');
	let localModel = $state('base');
	let connectionId = $state('');
	let hostedModel = $state('');
	let language = $state('');
	let saving = $state(false);
	let error = $state('');
	let loadedEtag = '';

	function load(data: SpeechSettings) {
		mode = data.mode;
		localModel = data.localModel;
		connectionId = data.hostedModel?.connectionId ?? '';
		hostedModel = data.hostedModel?.modelId ?? '';
		language = data.language ?? '';
	}

	$effect(() => {
		const data = settings.data;
		if (!data || data.etag === loadedEtag) return;
		loadedEtag = data.etag;
		load(data.settings);
	});

	// A connection is picked when there is one to pick.
	$effect(() => {
		if (mode === 'Hosted' && !connectionId && connections.length > 0)
			connectionId = connections[0].id;
	});

	const connection = $derived(connections.find((c) => c.id === connectionId));
	const discovered = createQuery(() => ({
		queryKey: providerQueryKeys.models(connectionId || undefined),
		queryFn: () => listModels({ connectionId }),
		enabled: !!connection && connection.kind === 'OpenAICompatible'
	}));
	const suggestions = $derived([
		...new Set([
			...(connection ? (suggestedSpeechModels[connection.kind] ?? []) : []),
			...(connection?.kind === 'OpenAICompatible'
				? (discovered.data ?? []).map((m) => m.modelId).filter((id) => /whisper|transcri/i.test(id))
				: [])
		])
	]);

	const dirty = $derived.by(() => {
		const saved = settings.data?.settings;
		if (!saved) return false;
		return (
			mode !== saved.mode ||
			localModel !== saved.localModel ||
			(mode === 'Hosted' &&
				(connectionId !== (saved.hostedModel?.connectionId ?? '') ||
					hostedModel.trim() !== (saved.hostedModel?.modelId ?? ''))) ||
			language !== (saved.language ?? '')
		);
	});

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : t('settings.saveFailed');
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		const current = settings.data;
		if (!current) return;
		saving = true;
		error = '';
		try {
			const saved = await saveSpeechSettings(current.etag, {
				mode,
				localModel,
				hostedModel:
					connectionId && hostedModel.trim() ? { connectionId, modelId: hostedModel.trim() } : null,
				language: language || null
			});
			queryClient.setQueryData(speechQueryKeys.settings, saved);
			speechStatus.set(saved.settings);
			toast.success(t('settings.saved'), { id: 'speech-saved' });
		} catch (e) {
			if (e instanceof ApiError && e.status === 412) {
				// Someone else saved: show theirs.
				loadedEtag = '';
				error = t('settings.speech.conflict');
			} else {
				error = message(e);
			}
			await queryClient.invalidateQueries({ queryKey: speechQueryKeys.settings });
		} finally {
			saving = false;
		}
	}

	async function refreshAfterModelChange() {
		await Promise.all([
			queryClient.invalidateQueries({ queryKey: speechQueryKeys.models }),
			queryClient.invalidateQueries({ queryKey: speechQueryKeys.settings })
		]);
		speechStatus.invalidate();
	}

	async function download(model: LocalSpeechModel) {
		try {
			await downloadSpeechModel(model.id);
		} catch (e) {
			toast.error(message(e));
		}
		await refreshAfterModelChange();
	}

	/** Deletes a downloaded model, or cancels a running download. */
	async function remove(model: LocalSpeechModel) {
		try {
			await deleteSpeechModel(model.id);
			if (model.state === 'Ready') toast.success(t('settings.speech.model.deleted'));
		} catch (e) {
			toast.error(message(e));
		}
		await refreshAfterModelChange();
	}

	const status = $derived(settings.data?.settings);
	const modelNote = (id: string): string => {
		const key = `settings.speech.model.note.${id}` as MessageKey;
		const text = t(key);
		return text === key ? '' : text;
	};

	// Try it: transcribes into a read-only box with the saved settings.
	let tryText = $state('');
</script>

<div class="flex flex-col gap-6" data-testid="speech-settings">
	<Card class="flex flex-col gap-5 p-5">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.speech')}</h2>
			<p class="text-sm text-muted-foreground">{t('settings.speech.body')}</p>
		</div>

		{#if settings.isError}
			<p role="alert" class="text-sm text-destructive">{settings.error?.message}</p>
		{:else if !settings.data}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{:else}
			<form class="flex flex-col gap-5" onsubmit={save}>
				<fieldset class="flex flex-col gap-2">
					<legend class="mb-2 text-sm font-medium">{t('settings.speech.mode')}</legend>
					<div
						class="flex flex-wrap gap-2"
						role="radiogroup"
						aria-label={t('settings.speech.mode')}
					>
						{#each modes as option (option.value)}
							<button
								type="button"
								role="radio"
								aria-checked={mode === option.value}
								class={cn(segment, mode === option.value ? selected : 'hover:bg-muted')}
								data-testid="speech-mode-{option.value}"
								onclick={() => (mode = option.value)}
							>
								{t(option.label)}
							</button>
						{/each}
					</div>
					<p class="text-xs text-muted-foreground">
						{t(modes.find((m) => m.value === mode)!.help)}
					</p>
				</fieldset>

				{#if mode === 'Local'}
					<fieldset class="flex flex-col gap-2" data-testid="speech-local">
						<legend class="mb-2 text-sm font-medium">{t('settings.speech.local')}</legend>
						{#if !status?.localAvailable}
							<p
								class="flex items-start gap-2 rounded-md border border-amber-500/50 bg-amber-500/10 p-3 text-sm"
								data-testid="speech-local-unavailable"
							>
								<TriangleAlert class="mt-0.5 size-4 shrink-0" />{t(
									'settings.speech.local.unavailable'
								)}
							</p>
						{:else if models.data}
							<ul class="flex flex-col divide-y rounded-md border">
								{#each models.data as model (model.id)}
									{@const percent =
										model.sizeBytes > 0
											? Math.floor((model.downloadedBytes / model.sizeBytes) * 100)
											: 0}
									<li
										class="flex flex-wrap items-center gap-3 px-3 py-2.5"
										data-testid="speech-model"
										data-model={model.id}
										data-state={model.state}
									>
										<label class="flex min-w-0 flex-1 items-start gap-3">
											<input
												type="radio"
												name="speech-local-model"
												class="mt-1"
												value={model.id}
												bind:group={localModel}
											/>
											<span class="flex min-w-0 flex-col gap-0.5">
												<span class="flex flex-wrap items-baseline gap-2">
													<span class="font-mono text-sm font-medium">{model.id}</span>
													<span class="text-xs text-muted-foreground">
														{formatBytes(model.sizeBytes)}
													</span>
													{#if model.state === 'Ready'}
														<span
															class="flex items-center gap-1 text-xs text-emerald-600 dark:text-emerald-400"
														>
															<CircleCheck class="size-3" />{t('settings.speech.model.ready')}
														</span>
													{/if}
												</span>
												{#if modelNote(model.id)}
													<span class="text-xs text-muted-foreground">{modelNote(model.id)}</span>
												{/if}
												{#if model.state === 'Failed' && model.error}
													<span role="alert" class="text-xs text-destructive">
														{t('settings.speech.model.failed', { error: model.error })}
													</span>
												{/if}
											</span>
										</label>
										{#if model.state === 'Downloading'}
											<span class="flex items-center gap-2">
												<span
													class="h-1.5 w-28 overflow-hidden rounded-full bg-muted"
													role="progressbar"
													aria-label={t('settings.speech.model.progress', { model: model.id })}
													aria-valuenow={percent}
													aria-valuemin={0}
													aria-valuemax={100}
												>
													<span
														class="block h-full bg-primary transition-[width]"
														style:width="{percent}%"
													></span>
												</span>
												<span class="w-9 text-right text-xs text-muted-foreground tabular-nums">
													{percent}%
												</span>
												<Button
													variant="ghost"
													size="icon"
													aria-label={t('settings.speech.model.cancelOf', { model: model.id })}
													title={t('common.cancel')}
													onclick={() => remove(model)}
													data-testid="speech-model-cancel"
												>
													<X />
												</Button>
											</span>
										{:else if model.state === 'Ready'}
											<Button
												variant="ghost"
												size="icon"
												aria-label={t('settings.speech.model.deleteOf', { model: model.id })}
												title={t('settings.speech.model.delete')}
												onclick={() => remove(model)}
												data-testid="speech-model-delete"
											>
												<Trash2 />
											</Button>
										{:else}
											<Button
												variant="outline"
												size="sm"
												onclick={() => download(model)}
												data-testid="speech-model-download"
											>
												<Download />{t('settings.speech.model.download')}
											</Button>
										{/if}
									</li>
								{/each}
							</ul>
						{:else}
							<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
						{/if}
					</fieldset>
				{:else if mode === 'Hosted'}
					<fieldset class="flex flex-col gap-4" data-testid="speech-hosted">
						<legend class="mb-2 text-sm font-medium">{t('settings.speech.hosted')}</legend>
						{#if providers.data && connections.length === 0}
							<p class="text-sm text-muted-foreground" data-testid="speech-no-connections">
								{t('settings.speech.hosted.none')}
								<a href="/settings/providers" class="underline underline-offset-2">
									{t('settings.speech.hosted.addProvider')}
								</a>
							</p>
						{:else}
							<div class="grid gap-4 sm:grid-cols-2">
								<div class="flex flex-col gap-1.5">
									<Label for="speech-connection">{t('settings.speech.hosted.connection')}</Label>
									<select
										id="speech-connection"
										bind:value={connectionId}
										class="h-9 rounded-md border bg-background px-2 text-sm"
										data-testid="speech-connection"
									>
										{#each connections as c (c.id)}
											<option value={c.id}>
												{c.name}{c.enabled ? '' : ` (${t('settings.speech.hosted.disabled')})`}
											</option>
										{/each}
									</select>
								</div>
								<div class="flex flex-col gap-1.5">
									<Label for="speech-hosted-model">{t('settings.speech.hosted.model')}</Label>
									<Input
										id="speech-hosted-model"
										list="speech-hosted-suggestions"
										bind:value={hostedModel}
										placeholder={suggestions[0] ?? ''}
										autocomplete="off"
										spellcheck="false"
										data-testid="speech-hosted-model"
									/>
									<datalist id="speech-hosted-suggestions">
										{#each suggestions as id (id)}<option value={id}></option>{/each}
									</datalist>
								</div>
							</div>
						{/if}
					</fieldset>
				{/if}

				{#if mode !== 'Off'}
					<div class="flex flex-col gap-1.5 sm:max-w-xs">
						<Label for="speech-language">{t('settings.speech.language')}</Label>
						<select
							id="speech-language"
							bind:value={language}
							class="h-9 rounded-md border bg-background px-2 text-sm"
							data-testid="speech-language"
						>
							<option value="">{t('settings.speech.language.auto')}</option>
							{#each languageCodes as code (code)}
								<option value={code}>{languageNames.of(code) ?? code}</option>
							{/each}
						</select>
						<p class="text-xs text-muted-foreground">{t('settings.speech.language.help')}</p>
					</div>
				{/if}

				<div class="flex flex-wrap items-center justify-between gap-3">
					<p class="flex items-center gap-1.5 text-sm" data-testid="speech-status" role="status">
						{#if dirty}
							<span class="text-muted-foreground">{t('settings.speech.status.unsaved')}</span>
						{:else if status?.ready}
							<CircleCheck class="size-4 text-emerald-600 dark:text-emerald-400" />
							{t('settings.speech.status.ready')}
						{:else if status?.mode === 'Off'}
							<span class="text-muted-foreground">{t('settings.speech.status.off')}</span>
						{:else}
							<TriangleAlert class="size-4 text-amber-600" />
							{status?.notReadyMessage ?? t('settings.speech.status.notReady')}
						{/if}
					</p>
					<Button type="submit" disabled={saving || !dirty} data-testid="speech-save">
						{#if saving}<LoaderCircle class="animate-spin" />{/if}{t('settings.speech.save')}
					</Button>
				</div>
				{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
			</form>
		{/if}
	</Card>

	{#if status?.ready && !dirty}
		<Card class="flex flex-col gap-3 p-5" data-testid="speech-try">
			<div class="flex flex-col gap-1">
				<h2 class="text-base font-semibold">{t('settings.speech.try')}</h2>
				<p class="text-sm text-muted-foreground">{t('settings.speech.try.body')}</p>
			</div>
			<div class="flex items-start gap-2">
				<textarea
					readonly
					rows="3"
					class="min-h-16 flex-1 resize-none rounded-md border bg-muted/40 p-2 text-sm"
					aria-label={t('settings.speech.try.result')}
					placeholder={t('settings.speech.try.placeholder')}
					data-testid="speech-try-result"
					value={tryText}></textarea>
				<DictationButton
					maxSeconds={status.maxAudioSeconds}
					oninsert={(text: string) => (tryText = text)}
					onerror={(e: unknown) => speechStatus.noteError(e)}
				/>
			</div>
		</Card>
	{/if}
</div>
