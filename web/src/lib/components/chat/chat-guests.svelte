<script lang="ts">
	import type { Schemas } from '#lib/api/client.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { t } from '#lib/i18n/t.ts';

	// A thread's guests, stacked beside the host (spec 23 §7.6); each opens its own side of the conversation.

	let { guests }: { guests: Schemas['ThreadGuestDto'][] } = $props();
</script>

<ul
	class="flex shrink-0 items-center gap-0.5"
	aria-label={t('chat.guests.label')}
	data-testid="chat-guests"
>
	{#each guests as guest (guest.agentId)}
		<li
			title={t('chat.guests.turns', { name: guest.name, count: guest.turnCount })}
			data-agent={guest.agentId}
		>
			<a href="/agents/{guest.agentId}/threads/{guest.guestThreadId}" class="block rounded-full">
				<AgentAvatar
					seed={guest.avatarSeed}
					agentId={guest.agentId}
					size={24}
					mode="static"
					class="rounded-full"
				/>
				<span class="sr-only">
					{t('chat.guests.turns', { name: guest.name, count: guest.turnCount })}
				</span>
			</a>
		</li>
	{/each}
</ul>
