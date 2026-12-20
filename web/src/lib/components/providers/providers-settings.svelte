<script lang="ts">
	import {
		ChevronDown,
		ChevronRight,
		KeyRound,
		Pencil,
		Plus,
		SquareTerminal,
		Trash2,
		Waypoints
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import CliAccountsSection from '#lib/components/cli-accounts/cli-accounts-section.svelte';
	import Menu, { type MenuItem } from '#lib/components/ui/menu.svelte';
	import { formatUsd } from '#lib/api/usage.ts';
	import {
		deleteProvider,
		listProviders,
		queryKeys,
		type ProviderConnection
	} from '#lib/api/providers.ts';
	import { t } from '#lib/i18n/t.ts';
	import ModelTable from './model-table.svelte';
	import ProviderDialog from './provider-dialog.svelte';
	import StatusDot from './status-dot.svelte';
	import { kindIcons, kindLabel } from './provider-ui.ts';

	/** Settings → Model providers (spec 04 §7): API providers and CLI accounts (spec 28 §7). */
	const queryClient = useQueryClient();
	const providers = createQuery(() => ({ queryKey: queryKeys.providers, queryFn: listProviders }));

	let dialogOpen = $state(false);
	let editing = $state<ProviderConnection | null>(null);
	let expanded = $state<Record<string, boolean>>({});
	let deleting = $state<ProviderConnection | null>(null);
	let deleteOpen = $state(false);
	let addingAccount = $state(false);

	const addItems = $derived<MenuItem[]>([
		{ label: t('providers.addApi'), icon: KeyRound, onselect: add },
		{
			label: t('cliAccounts.addShort'),
			icon: SquareTerminal,
			onselect: () => (addingAccount = true)
		}
	]);

	/** "$12.40 left of $20" or "No limit · $7.60 used" (spec 28 §6.10). */
	function balanceText(connection: ProviderConnection): string | null {
		const b = connection.balance;
		if (!b) return null;
		if (
			b.limitUsd !== null &&
			b.limitUsd !== undefined &&
			b.remainingUsd !== null &&
			b.remainingUsd !== undefined
		)
			return t('providers.balance.left', {
				left: formatUsd(Number(b.remainingUsd)),
				limit: formatUsd(Number(b.limitUsd))
			});
		if (b.usedUsd !== null && b.usedUsd !== undefined)
			return t('providers.balance.noLimit', { used: formatUsd(Number(b.usedUsd)) });
		return null;
	}

	function add() {
		editing = null;
		dialogOpen = true;
	}

	function edit(connection: ProviderConnection) {
		editing = connection;
		dialogOpen = true;
	}

	function askDelete(connection: ProviderConnection) {
		deleting = connection;
		deleteOpen = true;
	}

	async function remove() {
		if (!deleting) return;
		const connection = deleting;
		deleteOpen = false;
		try {
			await deleteProvider(connection.id);
			toast.success(t('providers.deleted'));
			await queryClient.invalidateQueries({ queryKey: queryKeys.providers });
			await queryClient.invalidateQueries({ queryKey: ['models'] });
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		}
	}
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="providers-settings">
	<div class="flex flex-wrap items-start justify-between gap-3">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.providers')}</h2>
			<p class="text-sm text-muted-foreground">{t('providers.description')}</p>
		</div>
		<Menu items={addItems}>
			{#snippet trigger({ props })}
				<Button {...props} data-testid="providers-add"><Plus />{t('providers.add')}</Button>
			{/snippet}
		</Menu>
	</div>
	<h3 class="text-sm font-semibold">{t('providers.apiTitle')}</h3>

	{#if providers.isError}
		<p role="alert" class="text-sm text-destructive">{providers.error?.message}</p>
	{:else if providers.isSuccess && providers.data.length === 0}
		<EmptyState
			icon={Waypoints}
			title={t('providers.empty.title')}
			body={t('providers.empty.body')}
		>
			<Button onclick={add}><Plus />{t('providers.add')}</Button>
		</EmptyState>
	{:else if providers.data}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each providers.data as connection (connection.id)}
				{@const Icon = kindIcons[connection.kind]}
				{@const isExpanded = expanded[connection.id] ?? false}
				<li class="flex flex-col gap-3 p-3" data-testid="provider-row">
					<div class="flex items-center gap-3">
						<StatusDot {connection} />
						<Icon class="size-4 shrink-0 text-muted-foreground" />
						<div class="flex min-w-0 flex-1 flex-col">
							<span class="truncate font-medium">{connection.name}</span>
							<span class="truncate text-xs text-muted-foreground">
								{t(kindLabel(connection.kind))}
								{#if connection.baseUrl}· {connection.baseUrl}{/if}
								{#if !connection.enabled}· {t('providers.disabled')}{/if}
							</span>
							<span class="truncate text-xs text-muted-foreground" data-testid="provider-usage">
								{t('providers.spend', {
									today: formatUsd(connection.usage.today.costUsd),
									week: formatUsd(connection.usage.last7Days.costUsd),
									month: formatUsd(connection.usage.last30Days.costUsd)
								})}
								{#if balanceText(connection)}· {balanceText(connection)}{/if}
							</span>
						</div>
						<Button
							variant="ghost"
							size="sm"
							aria-expanded={isExpanded}
							onclick={() => (expanded[connection.id] = !isExpanded)}
						>
							{#if isExpanded}<ChevronDown />{:else}<ChevronRight />{/if}
							{t('providers.modelCount', { count: connection.modelCount })}
						</Button>
						<Button
							variant="ghost"
							size="icon"
							aria-label={`${t('providers.edit')} ${connection.name}`}
							title={t('providers.edit')}
							onclick={() => edit(connection)}
						>
							<Pencil />
						</Button>
						<Button
							variant="ghost"
							size="icon"
							aria-label={`${t('providers.delete')} ${connection.name}`}
							title={t('providers.delete')}
							onclick={() => askDelete(connection)}
						>
							<Trash2 />
						</Button>
					</div>
					{#if connection.lastTestError}
						<p class="text-xs text-destructive">{connection.lastTestError}</p>
					{/if}
					{#if isExpanded}
						<ModelTable {connection} />
					{/if}
				</li>
			{/each}
		</ul>
	{/if}

	<CliAccountsSection bind:adding={addingAccount} />
</Card>

<ProviderDialog bind:open={dialogOpen} connection={editing} />

<Dialog bind:open={deleteOpen} title={t('providers.delete')}>
	<div class="flex flex-col gap-4 p-5">
		<p class="text-sm">{t('providers.delete.confirm', { name: deleting?.name ?? '' })}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('providers.cancel')}</Button>
			<Button variant="destructive" onclick={remove}>{t('providers.delete')}</Button>
		</div>
	</div>
</Dialog>
