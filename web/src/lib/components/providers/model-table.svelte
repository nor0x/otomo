<script lang="ts">
	import { Pencil, RefreshCw } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import {
		formatPrice,
		formatTokens,
		listModels,
		queryKeys,
		refreshModels,
		updateModel,
		type ModelInfo,
		type ProviderConnection
	} from '#lib/api/providers.ts';
	import { t } from '#lib/i18n/t.ts';
	import CapabilityBadges from './capability-badges.svelte';
	import ModelOverrideDialog from './model-override-dialog.svelte';

	/** The models of one connection, hidden ones included (spec 04 §7). */
	let { connection }: { connection: ProviderConnection } = $props();

	const queryClient = useQueryClient();
	const models = createQuery(() => ({
		queryKey: queryKeys.models(connection.id, true),
		queryFn: () => listModels({ connectionId: connection.id, includeHidden: true })
	}));

	const sorted = $derived(
		[...(models.data ?? [])].sort(
			(a, b) => Number(a.hidden) - Number(b.hidden) || a.displayName.localeCompare(b.displayName)
		)
	);

	let refreshing = $state(false);
	let editing = $state<ModelInfo | null>(null);
	let overrideOpen = $state(false);

	async function invalidate() {
		await queryClient.invalidateQueries({ queryKey: ['models'] });
		await queryClient.invalidateQueries({ queryKey: queryKeys.providers });
	}

	async function refresh() {
		refreshing = true;
		try {
			const result = await refreshModels(connection.id);
			toast.success(t('providers.refreshed', { ...result }));
			await invalidate();
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			refreshing = false;
		}
	}

	async function setVisible(model: ModelInfo, visible: boolean) {
		try {
			await updateModel(model.connectionId, model.modelId, { hidden: !visible });
			await invalidate();
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		}
	}

	function edit(model: ModelInfo) {
		editing = model;
		overrideOpen = true;
	}
</script>

<div class="flex flex-col gap-3" data-testid="model-table">
	<div class="flex items-center justify-between gap-2">
		<h3 class="text-sm font-medium">{t('providers.models')}</h3>
		<Button variant="outline" size="sm" disabled={refreshing} onclick={refresh}>
			<RefreshCw class={refreshing ? 'animate-spin' : ''} />
			{t('providers.refresh')}
		</Button>
	</div>

	{#if models.isError}
		<p role="alert" class="text-sm text-destructive">{models.error?.message}</p>
	{:else if models.isSuccess && sorted.length === 0}
		<p class="text-sm text-muted-foreground">{t('models.empty')}</p>
	{:else if sorted.length}
		<div class="overflow-x-auto rounded-md border">
			<table class="w-full text-sm">
				<thead class="bg-muted/50 text-left text-xs text-muted-foreground">
					<tr>
						<th class="px-3 py-2 font-medium">{t('models.column.model')}</th>
						<th class="px-3 py-2 font-medium">{t('models.column.capabilities')}</th>
						<th class="px-3 py-2 text-right font-medium">{t('models.column.context')}</th>
						<th class="px-3 py-2 text-right font-medium">{t('models.column.input')}</th>
						<th class="px-3 py-2 text-right font-medium">{t('models.column.output')}</th>
						<th class="px-3 py-2 text-center font-medium">{t('models.column.visible')}</th>
						<th class="px-3 py-2"><span class="sr-only">{t('models.column.actions')}</span></th>
					</tr>
				</thead>
				<tbody>
					{#each sorted as model (model.modelId)}
						<tr class="border-t" class:opacity-60={model.hidden} data-testid="model-row">
							<td class="px-3 py-2">
								<div class="flex items-center gap-2">
									<span class="font-medium">{model.displayName}</span>
									{#if model.source === 'Manual'}
										<Badge class="bg-accent px-2 font-normal text-accent-foreground">
											{t('models.manual')}
										</Badge>
									{/if}
								</div>
								{#if model.displayName !== model.modelId}
									<div class="font-mono text-xs text-muted-foreground">{model.modelId}</div>
								{/if}
							</td>
							<td class="px-3 py-2"><CapabilityBadges {model} /></td>
							<td class="px-3 py-2 text-right tabular-nums">{formatTokens(model.contextWindow)}</td>
							<td class="px-3 py-2 text-right tabular-nums">
								{formatPrice(model.inputPricePerMTokUsd)}
							</td>
							<td class="px-3 py-2 text-right tabular-nums">
								{formatPrice(model.outputPricePerMTokUsd)}
							</td>
							<td class="px-3 py-2 text-center">
								<input
									type="checkbox"
									class="accent-primary"
									checked={!model.hidden}
									aria-label={t('models.toggleHidden', { name: model.displayName })}
									onchange={(e) => setVisible(model, e.currentTarget.checked)}
								/>
							</td>
							<td class="px-3 py-2 text-right">
								<Button
									variant="ghost"
									size="icon"
									aria-label={t('models.override')}
									title={t('models.override')}
									onclick={() => edit(model)}
								>
									<Pencil />
								</Button>
							</td>
						</tr>
					{/each}
				</tbody>
			</table>
		</div>
	{/if}
</div>

<ModelOverrideDialog bind:open={overrideOpen} model={editing} />
