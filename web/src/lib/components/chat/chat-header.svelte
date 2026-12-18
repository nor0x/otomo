<script lang="ts">
	import type { Snippet } from 'svelte';
	import { ArrowLeft, UserPlus } from '@lucide/svelte';
	import type { Schemas } from '#lib/api/client.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import type { ReactionBatch } from '#lib/avatars/agent-life.svelte.ts';
	import { neutralExpression, type AgentExpression } from '#lib/avatars/expression.ts';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import { t } from '#lib/i18n/t.ts';

	let {
		agent,
		status,
		expression = neutralExpression,
		reaction = null,
		title,
		titleSlot,
		guests = [],
		oninvite,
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
		/** The thread's guests, stacked beside the host (spec 23 §7.6). */
		guests?: Schemas['ThreadGuestDto'][];
		/** "Invite": puts `@` into the composer. */
		oninvite?: () => void;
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
		<AgentAvatar
			seed={agent.appearance.avatarSeed}
			agentId={agent.id}
			size={28}
			{expression}
			{reaction}
		/>
	{/if}
	{#if guests.length}
		<ul
			class="-ml-4 flex -space-x-1.5"
			aria-label={t('chat.guests.label')}
			data-testid="chat-guests"
		>
			{#each guests as guest (guest.agentId)}
				<li
					title={t('chat.guests.turns', { name: guest.name, count: guest.turnCount })}
					data-agent={guest.agentId}
				>
					<a
						href="/agents/{guest.agentId}/threads/{guest.guestThreadId}"
						class="block rounded-full"
					>
						<AgentAvatar
							seed={guest.avatarSeed}
							agentId={guest.agentId}
							size={20}
							mode="static"
							class="rounded-full ring-2 ring-background"
						/>
						<span class="sr-only">
							{t('chat.guests.turns', { name: guest.name, count: guest.turnCount })}
						</span>
					</a>
				</li>
			{/each}
		</ul>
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
	{#if oninvite}
		<button
			type="button"
			class="rounded-md p-1.5 text-muted-foreground hover:bg-muted hover:text-foreground"
			aria-label={t('chat.guests.invite')}
			title={t('chat.guests.invite')}
			data-testid="chat-invite"
			onclick={oninvite}
		>
			<UserPlus class="size-4" />
		</button>
	{/if}
	{@render actions?.()}
</header>
