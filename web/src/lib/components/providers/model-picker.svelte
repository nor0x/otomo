<script lang="ts">
	import { Popover } from 'bits-ui';
	import { Check, ChevronsUpDown } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import Input from '#lib/components/ui/input.svelte';
	import {
		formatPrice,
		formatTokens,
		groupModels,
		listModels,
		listProviders,
		queryKeys,
		sameModel,
		type ModelCapability,
		type ModelInfo,
		type ModelRef,
		type ProviderConnection
	} from '#lib/api/providers.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import CapabilityBadges from './capability-badges.svelte';

	/**
	 * Picks a model from the enabled connections (spec 04 §7): grouped by connection, searchable, filtered by
	 * the required capability (chat models when none). `models` and `connections` replace the queries, for
	 * callers that already have them.
	 */
	let {
		value = $bindable(null),
		capability,
		id,
		disabled = false,
		models: givenModels,
		connections: givenConnections,
		onchange
	}: {
		value?: ModelRef | null;
		capability?: ModelCapability;
		id?: string;
		disabled?: boolean;
		models?: ModelInfo[];
		connections?: ProviderConnection[];
		onchange?: (value: ModelRef) => void;
	} = $props();

	const modelsQuery = createQuery(() => ({
		queryKey: queryKeys.models(undefined, false),
		queryFn: () => listModels({}),
		enabled: !givenModels
	}));
	const providersQuery = createQuery(() => ({
		queryKey: queryKeys.providers,
		queryFn: listProviders,
		enabled: !givenConnections
	}));

	let open = $state(false);
	let search = $state('');

	const models = $derived(givenModels ?? modelsQuery.data ?? []);
	const connections = $derived(givenConnections ?? providersQuery.data ?? []);
	const groups = $derived(groupModels(models, connections, capability, search));
	const selected = $derived(models.find((m) => sameModel(m, value)));
	const selectedConnection = $derived(connections.find((c) => c.id === value?.connectionId));

	function select(model: ModelInfo) {
		value = { connectionId: model.connectionId, modelId: model.modelId };
		onchange?.(value);
		open = false;
		search = '';
	}
</script>

<Popover.Root bind:open>
	<Popover.Trigger
		{id}
		{disabled}
		class="flex h-9 w-full items-center justify-between gap-2 rounded-md border border-input bg-surface px-3 text-left text-sm shadow-xs disabled:cursor-not-allowed disabled:opacity-50"
		data-testid="model-picker"
	>
		{#if value}
			<span class="truncate">
				{selected?.displayName ?? value.modelId}
				{#if selectedConnection}
					<span class="text-muted-foreground">· {selectedConnection.name}</span>
				{/if}
			</span>
		{:else}
			<span class="text-muted-foreground">{t('modelPicker.placeholder')}</span>
		{/if}
		<ChevronsUpDown class="size-4 shrink-0 text-muted-foreground" />
	</Popover.Trigger>
	<Popover.Portal>
		<Popover.Content
			align="start"
			sideOffset={4}
			class="z-50 flex max-h-96 w-(--bits-popover-anchor-width) min-w-80 flex-col rounded-md border bg-surface shadow-lg"
		>
			<div class="border-b p-2">
				<Input
					type="search"
					aria-label={t('modelPicker.search')}
					placeholder={t('modelPicker.search')}
					bind:value={search}
				/>
			</div>
			<div class="overflow-y-auto p-1" role="listbox" aria-label={t('modelPicker.placeholder')}>
				{#if connections.filter((c) => c.enabled).length === 0}
					<p class="p-3 text-sm text-muted-foreground">{t('modelPicker.noProviders')}</p>
				{:else if groups.length === 0}
					<p class="p-3 text-sm text-muted-foreground">{t('modelPicker.empty')}</p>
				{/if}
				{#each groups as group (group.connection.id)}
					<div role="group" aria-label={group.connection.name}>
						<div class="px-2 pt-2 pb-1 text-xs font-medium text-muted-foreground">
							{group.connection.name}
						</div>
						{#each group.models as model (model.modelId)}
							{@const isSelected = sameModel(model, value)}
							<button
								type="button"
								role="option"
								aria-selected={isSelected}
								class={cn(
									'flex w-full items-start gap-2 rounded-sm px-2 py-1.5 text-left text-sm hover:bg-muted focus-visible:bg-muted focus-visible:outline-none',
									isSelected && 'bg-accent text-accent-foreground'
								)}
								onclick={() => select(model)}
							>
								<Check class={cn('mt-0.5 size-4 shrink-0', !isSelected && 'invisible')} />
								<span class="flex min-w-0 flex-1 flex-col gap-1">
									<span class="truncate">{model.displayName}</span>
									<span class="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
										<CapabilityBadges {model} />
										{#if model.contextWindow}<span>{formatTokens(model.contextWindow)}</span>{/if}
										{#if model.inputPricePerMTokUsd !== null}
											<span>
												{formatPrice(model.inputPricePerMTokUsd)} / {formatPrice(
													model.outputPricePerMTokUsd
												)}
											</span>
										{/if}
									</span>
								</span>
							</button>
						{/each}
					</div>
				{/each}
			</div>
		</Popover.Content>
	</Popover.Portal>
</Popover.Root>
