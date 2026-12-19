<script lang="ts">
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { expressionFor } from '#lib/avatars/expression.ts';
	import { intOption, stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `agent-avatar` (spec 26 §5.4): an agent's living avatar alone, its expression following its state.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['agents']);
	const agent = $derived(findAgent(home.data.agents, options.agent));
	const size = $derived(intOption(options, 'size', 96, 24, 256));
</script>

{#if agent}
	<a
		href="/agents/{agent.id}"
		class="inline-flex"
		data-testid="home-agent-avatar"
		data-agent={agent.id}
	>
		<AgentAvatar
			seed={agent.avatarSeed}
			agentId={agent.id}
			{size}
			label={agent.name}
			expression={expressionFor({ status: agent.status, currentActivity: agent.activity })}
		/>
	</a>
{:else if home.data.agents}
	<BlockNote kind="notFound">
		{t('home.block.agentNotFound', { ref: stringOption(options, 'agent') ?? '' })}
	</BlockNote>
{/if}
