<script lang="ts">
	import type { Snippet } from 'svelte';
	import { Box } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { queryKeys, sandboxOfAgent, type Sandbox } from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { session } from '#lib/state/session.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// Finds an agent's sandbox and explains when there is none (no engine, or the agent has no sandbox), so the
	// terminal, files and ports views only deal with a sandbox that exists.

	let { agentId, children }: { agentId: string; children: Snippet<[Sandbox]> } = $props();

	const feature = $derived(session.meta?.features.sandbox ?? 'unavailable');
	const query = createQuery(() => ({
		queryKey: queryKeys.sandboxes(agentId),
		queryFn: () => sandboxOfAgent(agentId),
		enabled: feature === 'available'
	}));
</script>

{#if feature !== 'available'}
	<EmptyState
		icon={Box}
		title={feature === 'disabled'
			? t('onboarding.sandbox.disabled')
			: t('onboarding.sandbox.missing')}
		body={t('sandbox.agent.engineHelp')}
	>
		<Button variant="outline" size="sm" href="/settings/sandbox-engine">
			{t('settings.sandboxEngine')}
		</Button>
	</EmptyState>
{:else if query.isError}
	<p role="alert" class="p-4 text-sm text-destructive">
		{query.error instanceof ApiError ? query.error.title : query.error?.message}
	</p>
{:else if query.isPending}
	<p class="p-4 text-sm text-muted-foreground">{t('common.loading')}</p>
{:else if !query.data}
	<EmptyState icon={Box} title={t('sandbox.agent.none')} body={t('sandbox.agent.noneHelp')}>
		<Button variant="outline" size="sm" href="/agents/{agentId}/settings/sandbox">
			{t('sandbox.agent.enable')}
		</Button>
	</EmptyState>
{:else}
	{@render children(query.data)}
{/if}
