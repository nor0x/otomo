<script lang="ts">
	import { Gauge } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { getAgent, queryKeys as agentKeys } from '#lib/api/agents.ts';
	import { accountFor, listAccounts, queryKeys, reachedWindow } from '#lib/api/cli-accounts.ts';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import LimitBar from './limit-bar.svelte';

	// The composer's limit notice (spec 28 §6.8): while the account an external CLI agent uses has a reached window, say
	// when it resets. Messages are still accepted; the snapshot may be out of date.

	let { agentId }: { agentId: string } = $props();

	const agent = createQuery(() => ({
		queryKey: agentKeys.agent(agentId),
		queryFn: () => getAgent(agentId)
	}));
	const config = $derived(agent.data?.agent.currentVersion.config.harness.externalCli ?? null);
	const usesAccount = $derived(config?.auth === 'Account');
	const accounts = createQuery(() => ({
		queryKey: queryKeys.accounts,
		queryFn: listAccounts,
		enabled: usesAccount
	}));
	const account = $derived(
		usesAccount && config ? accountFor(accounts.data, config.cli, config.accountId) : null
	);
	const reached = $derived(account ? reachedWindow(account) : null);
</script>

{#if account && reached}
	<div
		class="mx-auto flex w-full max-w-3xl flex-col gap-2 rounded-lg border border-status-error/40 bg-status-error/5 px-3 py-2 text-xs"
		role="status"
		data-testid="account-limit-notice"
	>
		<p class="flex items-start gap-2">
			<Gauge class="mt-0.5 size-3.5 shrink-0 text-status-error" />
			<span class="min-w-0 flex-1">
				{reached.resetsAt
					? t('cliAccounts.notice.reached', {
							name: account.name,
							when: formatDateTime(reached.resetsAt)
						})
					: t('cliAccounts.notice.reachedNoReset', { name: account.name })}
				<a href="/settings/providers" class="underline">{t('cliAccounts.notice.open')}</a>
			</span>
		</p>
		<LimitBar window={reached} warnAtPercent={account.warnAtPercent} compact />
	</div>
{/if}
