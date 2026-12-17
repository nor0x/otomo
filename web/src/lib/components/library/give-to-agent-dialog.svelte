<script lang="ts">
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import {
		getAgent,
		listAgents,
		queryKeys,
		saveConfig,
		type AgentConfig
	} from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { giveToAgent, type Gift } from './give-to-agent.svelte.ts';

	// Picks an agent and saves a new version of it with the created skill or knowledge base (spec 23 §7.7), with a
	// change note. Agents that have it already are not offered.

	const queryClient = useQueryClient();
	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(),
		enabled: giveToAgent.open
	}));
	const gift = $derived(giveToAgent.gift);
	const has = (
		uses: { skillIds: string[]; knowledgeBaseIds: string[] } | null | undefined,
		g: Gift
	) =>
		g.kind === 'skill' ? !!uses?.skillIds.includes(g.id) : !!uses?.knowledgeBaseIds.includes(g.id);
	const candidates = $derived(
		gift ? (agents.data ?? []).filter((a) => a.harnessKind === 'Native' && !has(a.uses, gift)) : []
	);

	let busy = $state(false);

	function add(config: AgentConfig, g: Gift): AgentConfig {
		return g.kind === 'skill'
			? { ...config, skillIds: [...config.skillIds, g.id] }
			: {
					...config,
					knowledge: {
						...config.knowledge,
						knowledgeBaseIds: [...config.knowledge.knowledgeBaseIds, g.id]
					}
				};
	}

	async function give(agentId: string, agentName: string) {
		if (!gift) return;
		const g = gift;
		busy = true;
		try {
			const { agent, etag } = await getAgent(agentId);
			const note = t(g.kind === 'skill' ? 'library.give.noteSkill' : 'library.give.noteKnowledge', {
				name: g.name
			});
			await saveConfig(agentId, etag, add(agent.currentVersion.config, g), note);
			await queryClient.invalidateQueries({ queryKey: ['agent', agentId] });
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			toast.success(t('library.give.done', { name: g.name, agent: agentName }));
			giveToAgent.open = false;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.message : String(error));
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open={giveToAgent.open} title={t('library.give.title', { name: gift?.name ?? '' })}>
	<div class="flex flex-col gap-3 p-5" data-testid="give-to-agent">
		<p class="text-base font-semibold" aria-hidden="true">
			{t('library.give.title', { name: gift?.name ?? '' })}
		</p>
		{#if agents.isPending}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{:else if candidates.length === 0}
			<p class="text-sm text-muted-foreground">{t('library.give.none')}</p>
		{:else}
			<ul class="flex max-h-80 flex-col gap-1 overflow-y-auto">
				{#each candidates as agent (agent.id)}
					<li>
						<button
							type="button"
							class="flex w-full items-center gap-3 rounded-md px-3 py-2 text-left hover:bg-muted disabled:opacity-50"
							disabled={busy}
							data-testid="give-to"
							data-agent={agent.id}
							onclick={() => give(agent.id, agent.name)}
						>
							<AgentAvatar
								seed={agent.appearance.avatarSeed}
								agentId={agent.id}
								size={28}
								mode="static"
							/>
							<span class="text-sm font-medium">{agent.name}</span>
						</button>
					</li>
				{/each}
			</ul>
		{/if}
		<div class="flex justify-end">
			<Button variant="ghost" onclick={() => (giveToAgent.open = false)}>
				{t('common.cancel')}
			</Button>
		</div>
	</div>
</Dialog>
