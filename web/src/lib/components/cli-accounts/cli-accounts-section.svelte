<script lang="ts">
	import { onMount } from 'svelte';
	import { SquareTerminal } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { accountEvents, listAccounts, queryKeys } from '#lib/api/cli-accounts.ts';
	import type { ExternalCliKind } from '#lib/api/external-cli.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import AccountCard from './account-card.svelte';
	import AddAccountDialog from './add-account-dialog.svelte';

	// Settings → Model providers → CLI accounts (spec 28 §7): one card per account, kept current by
	// `cliAccount.updated` and `cliAccount.deleted`.

	let { adding = $bindable(false) }: { adding?: boolean } = $props();

	const queryClient = useQueryClient();
	const accounts = createQuery(() => ({ queryKey: queryKeys.accounts, queryFn: listAccounts }));
	let addCli = $state<ExternalCliKind>('ClaudeCode');
	const hub = useHub();

	onMount(() => {
		const refresh = () => void queryClient.invalidateQueries({ queryKey: queryKeys.accounts });
		const offs = accountEvents.map((type) => hub.on(type, refresh));
		offs.push(hub.onResynced(refresh));
		return () => offs.forEach((off) => off());
	});

	function add(cli: ExternalCliKind) {
		addCli = cli;
		adding = true;
	}
</script>

<section class="flex flex-col gap-3" data-testid="cli-accounts">
	<div class="flex flex-col gap-1">
		<h3 class="text-sm font-semibold">{t('cliAccounts.title')}</h3>
		<p class="text-sm text-muted-foreground">{t('cliAccounts.description')}</p>
	</div>
	{#if accounts.isError}
		<p role="alert" class="text-sm text-destructive">{accounts.error?.message}</p>
	{:else if accounts.isSuccess && accounts.data.length === 0}
		<EmptyState
			icon={SquareTerminal}
			title={t('cliAccounts.empty.title')}
			body={t('cliAccounts.empty.body')}
		>
			<div class="flex flex-wrap justify-center gap-2">
				<Button
					variant="outline"
					onclick={() => add('ClaudeCode')}
					data-testid="connect-ClaudeCode"
				>
					{t('cliAccounts.connect.ClaudeCode')}
				</Button>
				<Button variant="outline" onclick={() => add('Codex')} data-testid="connect-Codex">
					{t('cliAccounts.connect.Codex')}
				</Button>
			</div>
		</EmptyState>
	{:else if accounts.data}
		<ul class="flex flex-col gap-3">
			{#each accounts.data as account (account.id)}
				<AccountCard {account} />
			{/each}
		</ul>
	{/if}
</section>

<AddAccountDialog bind:open={adding} cli={addCli} />
