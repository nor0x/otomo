<script lang="ts">
	import type { Snippet } from 'svelte';
	import { ArrowLeft } from '@lucide/svelte';
	import type { Schemas } from '#lib/api/client.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import type { ReactionBatch } from '#lib/avatars/agent-life.svelte.ts';
	import { neutralExpression, type AgentExpression } from '#lib/avatars/expression.ts';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	let {
		agent,
		status,
		expression = neutralExpression,
		reaction = null,
		title,
		titleSlot,
		actions
	}: {
		agent: { id: string; name: string; appearance: Schemas['AgentAppearance'] } | null;
		status: Schemas['AgentStatus'] | null;
		/** The agent's face (spec 23 §6.2); its status is also in text next to it. */
		expression?: AgentExpression;
		reaction?: ReactionBatch | null;
		title: string;
		/** Replaces the plain title (inline editing). */
		titleSlot?: Snippet;
		actions?: Snippet;
	} = $props();
</script>

<svelte:head><title>{title ? `${title} · ` : ''}{agent?.name ?? ''} · otomo</title></svelte:head>

<header
	class="flex items-center gap-3 border-b px-3 py-2 sm:px-4 lg:pr-14"
	data-testid="chat-header"
>
	<a
		href="/"
		class="rounded-md p-1.5 text-muted-foreground hover:bg-muted sm:hidden"
		aria-label={t('chat.backToRoom')}
	>
		<ArrowLeft class="size-4" />
	</a>
	{#if agent}
		<!-- On phones the avatar opens the agent switcher (spec 23 §7.1); the rail does that job on larger screens. -->
		<button
			type="button"
			class="shrink-0 rounded-full sm:pointer-events-none"
			aria-label={t('rail.switchAgent')}
			data-testid="open-agent-switcher"
			onclick={() => (shell.switcherOpen = true)}
		>
			<AgentAvatar
				seed={agent.appearance.avatarSeed}
				agentId={agent.id}
				size={28}
				{expression}
				{reaction}
			/>
		</button>
	{/if}
	<div class="flex min-w-0 flex-1 flex-col">
		<div class="flex min-w-0 items-center gap-2">
			<span class="truncate text-sm font-semibold">{agent?.name ?? ''}</span>
			{#if status}<AgentStatus {status} />{/if}
		</div>
		{#if titleSlot}
			{@render titleSlot()}
		{:else if title}
			<span class="truncate text-xs text-muted-foreground" data-testid="thread-title">{title}</span>
		{/if}
	</div>
	{@render actions?.()}
</header>
