<script lang="ts">
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { ShieldAlert } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { ApiError } from '#lib/api/errors.ts';
	import { acknowledgeTerms, getCliStatus, queryKeys } from '#lib/api/external-cli.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The terms-of-service notice of spec 08 §8: always shown for external agents; acknowledged once per agent
	// (runs wait for it). Before the agent is saved as external there is nothing to acknowledge yet.

	let { agentId, saved }: { agentId: string; saved: boolean } = $props();

	const queryClient = useQueryClient();
	const status = createQuery(() => ({
		queryKey: queryKeys.status(agentId),
		queryFn: () => getCliStatus(agentId),
		enabled: saved
	}));
	let busy = $state(false);

	const acknowledgedAt = $derived(status.data?.termsAcknowledgedAt ?? null);

	async function acknowledge() {
		busy = true;
		try {
			queryClient.setQueryData(queryKeys.status(agentId), await acknowledgeTerms(agentId));
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
		}
	}
</script>

<section
	class="flex flex-col gap-3 rounded-lg border border-status-waiting/40 bg-status-waiting/5 p-4"
	data-testid="cli-terms"
	data-acknowledged={acknowledgedAt ? 'true' : 'false'}
>
	<h3 class="flex items-center gap-2 text-sm font-medium">
		<ShieldAlert class="size-4 shrink-0" />{t('agents.harness.termsTitle')}
	</h3>
	<p class="text-sm">{t('agents.harness.terms')}</p>
	{#if acknowledgedAt}
		<p class="text-xs text-muted-foreground">
			{t('agents.harness.termsAcknowledged', { date: formatDateTime(acknowledgedAt) })}
		</p>
	{:else if saved}
		<div class="flex flex-wrap items-center gap-3">
			<Button
				size="sm"
				disabled={busy || !status.data}
				onclick={acknowledge}
				data-testid="cli-terms-acknowledge"
			>
				{t('agents.harness.termsAcknowledge')}
			</Button>
			<span class="text-xs text-muted-foreground">{t('agents.harness.termsRequired')}</span>
		</div>
	{:else}
		<p class="text-xs text-muted-foreground">{t('agents.harness.termsAfterSave')}</p>
	{/if}
</section>
