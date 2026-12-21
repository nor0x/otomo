<script lang="ts">
	import { SquareTerminal } from '@lucide/svelte';
	import { accountState, tightestWindow, type CliAccount } from '#lib/api/cli-accounts.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import LimitBar from './limit-bar.svelte';

	// The account an external CLI agent uses, in the agent editor's Harness section (spec 28 §7): its status and the
	// window that limits it most, with a link to its card.

	let { account }: { account: CliAccount } = $props();

	const shown = $derived(accountState(account));
	const window = $derived(account.auth === 'Subscription' ? tightestWindow(account) : null);
</script>

<section
	class="flex flex-col gap-3 rounded-lg border p-4"
	data-testid="cli-account-summary"
	data-status={account.status}
>
	<div class="flex min-w-0 items-start gap-3">
		<SquareTerminal class="mt-0.5 size-4 shrink-0 text-muted-foreground" />
		<div class="flex min-w-0 flex-1 flex-col">
			<span class="truncate text-sm font-medium">{account.name}</span>
			<span
				class={cn(
					'text-xs',
					shown === 'signedIn' && 'text-status-ok',
					(shown === 'expiresSoon' || shown === 'notSignedIn') && 'text-status-waiting',
					(shown === 'expired' || shown === 'error') && 'text-status-error'
				)}
			>
				{#if shown === 'expiresSoon' && account.credentialExpiresAt}
					{t('cliAccounts.status.expiresIn', { when: ago(account.credentialExpiresAt) })}
				{:else}
					{t(`cliAccounts.status.${shown}`)}
				{/if}
				{#if account.plan}· {account.plan}{/if}
			</span>
		</div>
		<a href="/settings/providers" class="shrink-0 text-xs underline">{t('cliAccounts.openCard')}</a>
	</div>
	{#if window}
		<LimitBar {window} warnAtPercent={account.warnAtPercent} compact />
	{/if}
</section>
