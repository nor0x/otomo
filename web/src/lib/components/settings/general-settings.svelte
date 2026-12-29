<script lang="ts">
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { Save } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import {
		getWorkspace,
		timeZoneNames,
		updateWorkspace,
		workspaceSettingsKey,
		type WorkspaceWithEtag
	} from '#lib/api/workspace.ts';
	import { listSandboxTemplates, queryKeys as sandboxQueryKeys } from '#lib/api/sandboxes.ts';
	import type { ModelRef } from '#lib/api/providers.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import ModelPicker from '#lib/components/providers/model-picker.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Settings → General (spec 20 §6.1): workspace name, time zone, default models and template, log retention.
	// A multi-field form with one save button; the server checks every value again.

	const queryClient = useQueryClient();
	const workspace = createQuery(() => ({ queryKey: workspaceSettingsKey, queryFn: getWorkspace }));
	const templates = createQuery(() => ({
		queryKey: sandboxQueryKeys.templates,
		queryFn: listSandboxTemplates
	}));
	const zones = timeZoneNames();

	let loadedEtag = $state('');
	let name = $state('');
	let timeZone = $state('');
	let defaultModel = $state<ModelRef | null>(null);
	let smallTaskModel = $state<ModelRef | null>(null);
	let defaultEmbeddingModel = $state<ModelRef | null>(null);
	let defaultSandboxTemplateId = $state('');
	let retentionDays = $state(30);
	let cliUpdateStart = $state('03:00');
	let cliUpdateHours = $state(4);
	let busy = $state(false);
	let error = $state('');

	function load(value: WorkspaceWithEtag) {
		const s = value.workspace.settings;
		loadedEtag = value.etag;
		name = value.workspace.name;
		timeZone = s.timeZone ?? '';
		defaultModel = s.defaultModel ?? null;
		smallTaskModel = s.smallTaskModel ?? null;
		defaultEmbeddingModel = s.defaultEmbeddingModel ?? null;
		defaultSandboxTemplateId = s.defaultSandboxTemplateId ?? '';
		retentionDays = s.retentionDays ?? 30;
		cliUpdateStart = s.cliUpdates?.start ?? '03:00';
		cliUpdateHours = s.cliUpdates?.hours ?? 4;
	}

	// Fill the form once per loaded version, so typing is not overwritten by refetches.
	$effect(() => {
		const value = workspace.data;
		if (value && value.etag !== loadedEtag) load(value);
	});

	async function save(event: SubmitEvent) {
		event.preventDefault();
		const current = workspace.data;
		if (!current) return;
		busy = true;
		error = '';
		try {
			const saved = await updateWorkspace(current.etag, {
				name: name.trim(),
				settings: {
					...current.workspace.settings,
					timeZone: timeZone.trim() || null,
					defaultModel,
					smallTaskModel,
					defaultEmbeddingModel,
					defaultSandboxTemplateId: defaultSandboxTemplateId || null,
					retentionDays,
					cliUpdates: { start: cliUpdateStart, hours: cliUpdateHours }
				}
			});
			queryClient.setQueryData(workspaceSettingsKey, saved);
			load(saved);
			toast.success(t('settings.general.saved'));
		} catch (e) {
			error =
				e instanceof ApiError && e.status === 412
					? t('settings.general.conflict')
					: e instanceof ApiError
						? (e.detail ?? e.title)
						: String(e);
		} finally {
			busy = false;
		}
	}
</script>

<Card class="flex flex-col gap-6 p-5" data-testid="general-settings">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('settings.general')}</h2>
		<p class="text-sm text-muted-foreground">{t('settings.general.body')}</p>
	</div>

	{#if workspace.isPending}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else if workspace.isError}
		<p class="text-sm text-destructive" role="alert">{t('settings.general.loadFailed')}</p>
	{:else}
		<form class="flex flex-col gap-5" onsubmit={save}>
			<div class="flex flex-col gap-1.5">
				<Label for="ws-name">{t('settings.general.name')}</Label>
				<Input id="ws-name" bind:value={name} maxlength={100} required />
			</div>

			<div class="flex flex-col gap-1.5">
				<Label for="ws-zone">{t('settings.general.timeZone')}</Label>
				<Input
					id="ws-zone"
					bind:value={timeZone}
					list="ws-zone-list"
					placeholder={workspace.data?.workspace.serverTimeZone}
					autocomplete="off"
				/>
				<datalist id="ws-zone-list">
					{#each zones as zone (zone)}<option value={zone}></option>{/each}
				</datalist>
				<p class="text-xs text-muted-foreground">
					{t('settings.general.timeZoneHelp', {
						zone: workspace.data?.workspace.serverTimeZone ?? ''
					})}
				</p>
			</div>

			<div class="flex flex-col gap-1.5">
				<Label for="ws-model">{t('settings.general.defaultModel')}</Label>
				<ModelPicker id="ws-model" bind:value={defaultModel} />
			</div>

			<div class="flex flex-col gap-1.5">
				<Label for="ws-small-model">{t('settings.general.smallTaskModel')}</Label>
				<ModelPicker id="ws-small-model" bind:value={smallTaskModel} />
				<p class="text-xs text-muted-foreground">{t('settings.general.smallTaskModelHelp')}</p>
			</div>

			<div class="flex flex-col gap-1.5">
				<Label for="ws-embedding">{t('settings.general.defaultEmbeddingModel')}</Label>
				<ModelPicker id="ws-embedding" capability="embedding" bind:value={defaultEmbeddingModel} />
			</div>

			<div class="flex flex-col gap-1.5">
				<Label for="ws-template">{t('settings.general.defaultTemplate')}</Label>
				<select
					id="ws-template"
					class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
					bind:value={defaultSandboxTemplateId}
				>
					<option value="">{t('settings.general.noDefaultTemplate')}</option>
					{#each templates.data ?? [] as template (template.id)}
						<option value={template.id}>{template.name}</option>
					{/each}
				</select>
			</div>

			<div class="flex flex-col gap-1.5">
				<Label for="ws-retention">{t('settings.general.retention')}</Label>
				<Input
					id="ws-retention"
					type="number"
					min={1}
					max={3650}
					class="w-32"
					bind:value={retentionDays}
					required
				/>
				<p class="text-xs text-muted-foreground">{t('settings.general.retentionHelp')}</p>
			</div>

			<fieldset class="flex flex-col gap-1.5" data-testid="general-cli-updates">
				<legend class="text-sm font-medium">{t('settings.general.cliUpdates')}</legend>
				<div class="flex flex-wrap items-end gap-3">
					<div class="flex flex-col gap-1.5">
						<Label for="ws-cli-start">{t('settings.general.cliUpdatesStart')}</Label>
						<Input
							id="ws-cli-start"
							type="time"
							class="w-32"
							bind:value={cliUpdateStart}
							required
						/>
					</div>
					<div class="flex flex-col gap-1.5">
						<Label for="ws-cli-hours">{t('settings.general.cliUpdatesHours')}</Label>
						<Input
							id="ws-cli-hours"
							type="number"
							min={1}
							max={24}
							class="w-24"
							bind:value={cliUpdateHours}
							required
						/>
					</div>
				</div>
				<p class="text-xs text-muted-foreground">{t('settings.general.cliUpdatesHelp')}</p>
			</fieldset>

			{#if error}<p class="text-sm text-destructive" role="alert">{error}</p>{/if}
			<div>
				<Button type="submit" disabled={busy} data-testid="general-save">
					<Save />{t('settings.general.save')}
				</Button>
			</div>
		</form>
	{/if}
</Card>
