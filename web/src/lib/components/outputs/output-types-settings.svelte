<script lang="ts">
	import { ArrowLeft, Plus } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import AvatarStack from '#lib/components/library/avatar-stack.svelte';
	import { usersOf } from '#lib/components/library/uses.ts';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import {
		getOutputType,
		listOutputTypes,
		outputTypeQueryKeys,
		type OutputTypeWithEtag
	} from '#lib/api/output-types.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { kindIcons } from '#lib/artifacts/kinds.ts';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import OutputTypeEditor from './output-type-editor.svelte';

	// Settings → Output types (spec 14 §7): the list, and the editor at `?type=<id>` (`new` for a new one).

	const queryClient = useQueryClient();
	const types = createQuery(() => ({
		queryKey: outputTypeQueryKeys.all,
		queryFn: listOutputTypes
	}));

	const selectedId = $derived(page.url.searchParams.get('type'));
	let current = $state<OutputTypeWithEtag | null>(null);
	let loadError = $state('');

	$effect(() => {
		const id = selectedId;
		current = null;
		loadError = '';
		if (!id || id === 'new') return;
		getOutputType(id).then(
			(result) => {
				if (selectedId === id) current = result;
			},
			(error) => (loadError = error instanceof ApiError ? error.title : String(error))
		);
	});

	function open(id: string | null) {
		void goto(id ? `/settings/output-types?type=${id}` : '/settings/output-types');
	}

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: outputTypeQueryKeys.all });
	}

	const usingAgents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="output-types-settings">
	{#if selectedId}
		<div class="flex items-center gap-2">
			<Button
				variant="ghost"
				size="icon"
				aria-label={t('outputTypes.back')}
				onclick={() => open(null)}
			>
				<ArrowLeft />
			</Button>
			<h2 class="text-base font-semibold">
				{selectedId === 'new' ? t('outputTypes.new') : (current?.type.name ?? '')}
			</h2>
			{#if current?.type.isBuiltIn}<Badge>{t('outputTypes.builtIn')}</Badge>{/if}
		</div>
		{#if loadError}
			<p role="alert" class="text-sm text-destructive">{loadError}</p>
		{:else if selectedId === 'new' || current}
			{#key current?.type.id ?? 'new'}
				<OutputTypeEditor
					type={current?.type ?? null}
					etag={current?.etag ?? ''}
					onsaved={async (result: OutputTypeWithEtag) => {
						const created = selectedId === 'new';
						current = result;
						await refresh();
						if (created) open(result.type.id);
					}}
					ondeleted={async () => {
						await refresh();
						open(null);
					}}
					oncopied={async (copy: OutputTypeWithEtag) => {
						toast.success(t('outputTypes.copied', { name: copy.type.name }));
						await refresh();
						open(copy.type.id);
					}}
				/>
			{/key}
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	{:else}
		<div class="flex flex-wrap items-start justify-between gap-3">
			<div class="flex flex-col gap-1">
				<h2 class="text-base font-semibold">{t('settings.outputTypes')}</h2>
				<p class="text-sm text-muted-foreground">{t('outputTypes.description.page')}</p>
			</div>
			<Button onclick={() => open('new')}><Plus />{t('outputTypes.new')}</Button>
		</div>
		{#if types.isError}
			<p role="alert" class="text-sm text-destructive">{types.error?.message}</p>
		{:else if types.data}
			<ul class="flex flex-col divide-y rounded-md border">
				{#each types.data as type (type.id)}
					{@const Icon = kindIcons[type.kind]}
					<li>
						<button
							type="button"
							class="flex w-full items-center gap-3 p-3 text-left hover:bg-muted"
							data-testid="output-type-row"
							onclick={() => open(type.id)}
						>
							<Icon class="size-4 shrink-0 text-muted-foreground" />
							<span class="flex min-w-0 flex-1 flex-col">
								<span class="truncate font-medium">{type.name}</span>
								<span class="truncate text-xs text-muted-foreground">
									{type.description || t(`artifacts.kind.${type.kind}`)}
								</span>
							</span>
							{#if type.isBuiltIn}<Badge>{t('outputTypes.builtIn')}</Badge>{/if}
							<AvatarStack agents={usersOf(usingAgents.data, 'outputType', type.id)} />
							<span class="text-xs whitespace-nowrap text-muted-foreground">
								{t('outputTypes.usedByCount', { count: type.usedBy.length })}
							</span>
						</button>
					</li>
				{/each}
			</ul>
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	{/if}
</Card>
