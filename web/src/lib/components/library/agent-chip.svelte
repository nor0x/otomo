<script lang="ts">
	import { X } from '@lucide/svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The `?agent=` filter of a Library page as a removable chip (spec 23 §7.4, §7.7).

	let {
		agent,
		onremove
	}: {
		agent: { id: string; name: string; appearance: { avatarSeed?: string | null } } | undefined;
		onremove: () => void;
	} = $props();
</script>

{#if agent}
	<span
		class="inline-flex items-center gap-1.5 rounded-full border bg-muted/50 py-0.5 pr-1 pl-0.5 text-sm"
		data-testid="agent-filter-chip"
		data-agent={agent.id}
	>
		<AgentAvatar seed={agent.appearance.avatarSeed} agentId={agent.id} size={20} mode="static" />
		{agent.name}
		<button
			type="button"
			class="rounded-full p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground"
			aria-label={t('library.removeFilter', { name: agent.name })}
			onclick={onremove}
		>
			<X class="size-3.5" />
		</button>
	</span>
{/if}
