<script lang="ts">
	import type { AgentSummary } from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';
	import AgentChip from './agent-chip.svelte';

	// The agent filter of a Library page (spec 23 §7.7): a select of the agents, or, once one is chosen (also from a
	// `?agent=` link), its removable avatar chip.

	let {
		agents,
		value,
		onchange
	}: {
		agents: readonly AgentSummary[] | undefined;
		value: string;
		onchange: (id: string) => void;
	} = $props();

	const chosen = $derived((agents ?? []).find((a) => a.id === value));
</script>

{#if value}
	<AgentChip agent={chosen} onremove={() => onchange('')} />
{:else}
	<select
		class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
		aria-label={t('library.filterAgent')}
		data-testid="agent-filter"
		{value}
		onchange={(event) => onchange(event.currentTarget.value)}
	>
		<option value="">{t('library.allAgents')}</option>
		{#each agents ?? [] as agent (agent.id)}
			<option value={agent.id}>{agent.name}</option>
		{/each}
	</select>
{/if}
