<script lang="ts">
	import { Cpu, MessageSquarePlus, UserRound } from '@lucide/svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { expressionFor } from '#lib/avatars/expression.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { intOption, listOption, stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `agent` (spec 26 §5.4): one agent with its avatar, name, status, activity and actions.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['agents']);
	const agent = $derived(findAgent(home.data.agents, options.agent));
	const size = $derived(intOption(options, 'size', 64, 24, 256));
	const actions = $derived(
		listOption(options, 'actions', ['chat', 'newThread', 'profile', 'computer'] as const) ?? [
			'chat'
		]
	);
</script>

{#if agent}
	<div
		class="flex items-center gap-3"
		data-testid="home-agent"
		data-agent={agent.id}
		data-status={agent.status}
	>
		<AgentAvatar
			seed={agent.avatarSeed}
			agentId={agent.id}
			{size}
			expression={expressionFor({ status: agent.status, currentActivity: agent.activity })}
		/>
		<div class="flex min-w-0 flex-col gap-1">
			<a href="/agents/{agent.id}" class="truncate font-medium hover:underline">{agent.name}</a>
			<span class="text-xs text-muted-foreground">
				{t(`agents.status.${agent.status}`)}{agent.activity ? ` · ${agent.activity}` : ''}
			</span>
			<span class="flex flex-wrap gap-1">
				{#each actions as action (action)}
					{#if action === 'chat' || action === 'newThread'}
						<Button size="sm" variant="outline" href="/agents/{agent.id}/threads/new">
							<MessageSquarePlus />{t(
								action === 'chat' ? 'home.agent.chat' : 'home.agent.newThread'
							)}
						</Button>
					{:else if action === 'profile'}
						<Button size="sm" variant="ghost" href="/agents/{agent.id}/profile">
							<UserRound />{t('home.agent.profile')}
						</Button>
					{:else if action === 'computer' && agent.hasComputer}
						<Button size="sm" variant="ghost" href="/agents/{agent.id}/computer">
							<Cpu />{t('home.agent.computer')}
						</Button>
					{/if}
				{/each}
			</span>
		</div>
	</div>
{:else if home.data.agents}
	<BlockNote kind="notFound">
		{t('home.block.agentNotFound', { ref: stringOption(options, 'agent') ?? '' })}
	</BlockNote>
{/if}
