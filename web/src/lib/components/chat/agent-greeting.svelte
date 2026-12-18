<script lang="ts">
	import { onMount } from 'svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import type { ReactionBatch } from '#lib/avatars/agent-life.svelte.ts';
	import { neutralExpression, type AgentExpression } from '#lib/avatars/expression.ts';
	import { t } from '#lib/i18n/t.ts';
	import { greetingText } from './greeting.ts';

	// The empty chat (spec 23 §7.5): the agent's living avatar greets the user with a speech bubble built here from
	// its name and description. The greeting is not a message and is not stored.

	let {
		agentId,
		seed,
		name,
		description = '',
		expression = neutralExpression,
		reaction = null
	}: {
		agentId: string;
		seed: string | null | undefined;
		name: string;
		description?: string | null;
		/** The agent's live expression; while it greets, it talks. */
		expression?: AgentExpression;
		reaction?: ReactionBatch | null;
	} = $props();

	let greeting = $state(true);
	const hello: ReactionBatch = {
		id: 1,
		items: [{ emote: { mood: 'happy', ms: 1500 }, react: 'bounce' }]
	};
	const shown = $derived<AgentExpression>(
		greeting && expression.mood === 'neutral'
			? { ...expression, talking: true, gaze: 'viewer' }
			: expression
	);

	onMount(() => {
		const timer = setTimeout(() => (greeting = false), 1800);
		return () => clearTimeout(timer);
	});
</script>

<div class="flex flex-col items-center gap-4 px-4 text-center" data-testid="agent-greeting">
	<div
		class="relative max-w-md rounded-2xl border bg-surface px-4 py-3 text-sm shadow-sm after:absolute after:-bottom-2 after:left-1/2 after:size-4 after:-translate-x-1/2 after:rotate-45 after:border-r after:border-b after:bg-surface"
		data-testid="agent-greeting-bubble"
	>
		{greetingText(name, description)}
	</div>
	<AgentAvatar
		{seed}
		{agentId}
		size={96}
		mode="live"
		expression={shown}
		reaction={reaction ?? hello}
		interactive
	/>
	<p class="max-w-sm text-xs text-muted-foreground">{t('chat.empty.body')}</p>
</div>
