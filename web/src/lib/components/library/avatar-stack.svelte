<script lang="ts">
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Overlapping static faces of the agents that use or made something (spec 23 §6.8): at most `max`, then "+N".
	// The names are the accessible label; the faces are decoration.

	type Face = { id: string; name: string; appearance: { avatarSeed?: string | null } };

	let {
		agents,
		label = 'library.usedBy',
		max = 4,
		size = 20,
		class: className
	}: {
		agents: readonly Face[];
		label?: 'library.usedBy' | 'library.madeBy' | 'library.agents';
		max?: number;
		size?: number;
		class?: string;
	} = $props();

	const shown = $derived(agents.slice(0, max));
	const names = $derived(agents.map((a) => a.name).join(', '));
</script>

{#if agents.length}
	<span
		class={cn('inline-flex items-center', className)}
		role="img"
		aria-label={t(label, { names })}
		title={t(label, { names })}
		data-testid="avatar-stack"
		data-count={agents.length}
	>
		{#each shown as agent, i (agent.id)}
			<span class={cn('rounded-full ring-2 ring-background', i > 0 && '-ml-1.5')}>
				<AgentAvatar seed={agent.appearance.avatarSeed} agentId={agent.id} {size} mode="static" />
			</span>
		{/each}
		{#if agents.length > max}
			<span class="ml-1 text-xs text-muted-foreground">+{agents.length - max}</span>
		{/if}
	</span>
{/if}
