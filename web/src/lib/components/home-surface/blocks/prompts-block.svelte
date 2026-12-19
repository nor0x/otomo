<script lang="ts">
	import { goto } from '$app/navigation';
	import { SquareSlash } from '@lucide/svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { listOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent, routeFor, setComposeDraft } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `prompts` (spec 26 §5.4): buttons for slash commands. A click opens the composer with the command (the
	// `compose` intent, §6.6); the user sends.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['prompts', 'agents']);
	const prompts = $derived.by(() => {
		const all = home.data.prompts ?? [];
		const names = listOption(options, 'prompts');
		return names?.length ? all.filter((p) => names.includes(p.name)) : all;
	});

	function open(prompt: { name: string; agentId: string | null }) {
		const agents = home.data.agents ?? [];
		const agent =
			findAgent(agents, prompt.agentId) ?? findAgent(agents, options.agent) ?? agents[0];
		const path = agent && routeFor('agent.chat', { agent: agent.id });
		if (!agent || !path) return;
		setComposeDraft(agent.id, `/${prompt.name} `);
		void goto(path);
	}
</script>

{#if !home.data.prompts}
	<BlockNote kind="loading">{t('common.loading')}</BlockNote>
{:else if prompts.length === 0}
	<BlockNote>{t('home.prompts.none')}</BlockNote>
{:else}
	<div class="flex flex-wrap gap-2" data-testid="home-prompts">
		{#each prompts as prompt (prompt.id)}
			<Button size="sm" variant="outline" title={prompt.description} onclick={() => open(prompt)}>
				<SquareSlash />{prompt.name}
			</Button>
		{/each}
	</div>
{/if}
