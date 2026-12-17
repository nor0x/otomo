<script lang="ts">
	import type { Component } from 'svelte';
	import {
		Archive,
		BookOpen,
		Bot,
		Box,
		CalendarClock,
		ChartColumn,
		FileStack,
		FileType,
		Plug,
		ScrollText,
		Sparkles
	} from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { listAgents, queryKeys as agentQueryKeys, type AgentSummary } from '#lib/api/agents.ts';
	import { artifactQueryKeys, listArtifacts } from '#lib/api/artifacts.ts';
	import { jobQueryKeys, listJobs } from '#lib/api/jobs.ts';
	import { knowledgeQueryKeys, listKnowledgeBases } from '#lib/api/knowledge.ts';
	import { listMcpServers, mcpQueryKeys } from '#lib/api/mcp.ts';
	import { listOutputTypes, outputTypeQueryKeys } from '#lib/api/output-types.ts';
	import { listSandboxTemplates, queryKeys as sandboxQueryKeys } from '#lib/api/sandboxes.ts';
	import { listSkills, skillQueryKeys } from '#lib/api/skills.ts';
	import { formatUsd, getUsageSummary, usageQueryKeys } from '#lib/api/usage.ts';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import AvatarStack from '#lib/components/library/avatar-stack.svelte';
	import { usersOfAny } from '#lib/components/library/uses.ts';
	import Card from '#lib/components/ui/card.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { session } from '#lib/state/session.svelte.ts';

	// The Library (spec 23 §7.7): every page about what the agents know, can and make, each a tile with a count and
	// the faces of the agents that use it. Output types, MCP servers and sandbox templates open their Settings sections.

	const artifactSample = 100;

	const agents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));
	const archivedAgents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(true),
		queryFn: () => listAgents(true)
	}));
	const artifacts = createQuery(() => ({
		queryKey: [...artifactQueryKeys.list({}), 'library'],
		queryFn: () => listArtifacts({}, undefined, artifactSample)
	}));
	const jobs = createQuery(() => ({
		queryKey: jobQueryKeys.list(false),
		queryFn: () => listJobs({ archived: false })
	}));
	const bases = createQuery(() => ({
		queryKey: knowledgeQueryKeys.all,
		queryFn: listKnowledgeBases
	}));
	const skills = createQuery(() => ({ queryKey: skillQueryKeys.all, queryFn: listSkills }));
	const outputTypes = createQuery(() => ({
		queryKey: outputTypeQueryKeys.all,
		queryFn: listOutputTypes
	}));
	const mcpAvailable = $derived(session.meta?.features.mcp === 'available');
	const mcpServers = createQuery(() => ({
		queryKey: mcpQueryKeys.all,
		queryFn: listMcpServers,
		enabled: mcpAvailable
	}));
	const templates = createQuery(() => ({
		queryKey: sandboxQueryKeys.templates,
		queryFn: listSandboxTemplates
	}));
	const usage = createQuery(() => ({
		queryKey: usageQueryKeys.summary,
		queryFn: getUsageSummary
	}));

	const agentOf = $derived(new Map((agents.data ?? []).map((a) => [a.id, a])));
	const byIds = (ids: string[]): AgentSummary[] =>
		ids
			.filter((id, i) => ids.indexOf(id) === i)
			.flatMap((id) => {
				const agent = agentOf.get(id);
				return agent ? [agent] : [];
			});

	type Tile = {
		id: string;
		href: string;
		label: MessageKey;
		icon: Component;
		count: string | null;
		faces: AgentSummary[];
		facesLabel?: 'library.usedBy' | 'library.madeBy' | 'library.agents';
	};
	const count = (n: number | undefined) => (n === undefined ? null : String(n));

	const tiles = $derived<Tile[]>([
		{
			id: 'agents',
			href: '/agents',
			label: 'nav.agents',
			icon: Bot,
			count: count(agents.data?.length),
			faces: agents.data ?? [],
			facesLabel: 'library.agents'
		},
		{
			id: 'artifacts',
			href: '/artifacts',
			label: 'nav.artifacts',
			icon: FileStack,
			count: artifacts.data
				? artifacts.data.nextCursor
					? `${artifactSample}+`
					: String(artifacts.data.items.length)
				: null,
			faces: byIds((artifacts.data?.items ?? []).map((a) => a.agentId)),
			facesLabel: 'library.madeBy'
		},
		{
			id: 'knowledge',
			href: '/knowledge',
			label: 'nav.knowledge',
			icon: BookOpen,
			count: count(bases.data?.length),
			faces: usersOfAny(agents.data, 'knowledgeBase')
		},
		{
			id: 'skills',
			href: '/skills',
			label: 'nav.skills',
			icon: Sparkles,
			count: count(skills.data?.length),
			faces: usersOfAny(agents.data, 'skill')
		},
		{
			id: 'jobs',
			href: '/jobs',
			label: 'nav.jobs',
			icon: CalendarClock,
			count: count(jobs.data?.length),
			faces: byIds((jobs.data ?? []).map((j) => j.agentId))
		},
		{
			id: 'output-types',
			href: '/settings/output-types',
			label: 'settings.outputTypes',
			icon: FileType,
			count: count(outputTypes.data?.length),
			faces: usersOfAny(agents.data, 'outputType')
		},
		...(mcpAvailable
			? [
					{
						id: 'mcp',
						href: '/settings/mcp',
						label: 'settings.mcp' as MessageKey,
						icon: Plug,
						count: count(mcpServers.data?.length),
						faces: usersOfAny(agents.data, 'mcpServer')
					}
				]
			: []),
		{
			id: 'sandbox-templates',
			href: '/settings/sandbox-templates',
			label: 'settings.sandboxTemplates',
			icon: Box,
			count: count(templates.data?.length),
			faces: usersOfAny(agents.data, 'sandboxTemplate')
		},
		{
			id: 'usage',
			href: '/usage',
			label: 'nav.usage',
			icon: ChartColumn,
			count: usage.data ? formatUsd(usage.data.last30Days.costUsd) : null,
			faces: byIds((usage.data?.topAgents ?? []).map((r) => r.key)),
			facesLabel: 'library.agents'
		},
		{
			id: 'logs',
			href: '/logs',
			label: 'nav.logs',
			icon: ScrollText,
			count: null,
			faces: []
		}
	]);
</script>

<PageHeader title={t('nav.library')} />

<div class="mx-auto flex max-w-5xl flex-col gap-4 p-4 sm:p-6" data-testid="library">
	<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
		{#each tiles as tile (tile.id)}
			<li>
				<a href={tile.href} class="block h-full" data-testid="library-tile" data-tile={tile.id}>
					<Card class="flex h-full flex-col gap-3 p-4 transition-colors hover:bg-muted/40">
						<div class="flex items-center gap-2">
							<tile.icon class="size-4 text-muted-foreground" />
							<span class="flex-1 font-medium">{t(tile.label)}</span>
							{#if tile.count !== null}
								<span
									class="text-sm text-muted-foreground tabular-nums"
									data-testid="library-count"
								>
									{tile.count}
								</span>
							{/if}
						</div>
						{#if tile.id === 'usage'}
							<p class="text-xs text-muted-foreground">{t('library.usageHint')}</p>
						{/if}
						<div class="mt-auto min-h-5">
							<AvatarStack agents={tile.faces} label={tile.facesLabel} max={6} />
						</div>
					</Card>
				</a>
			</li>
		{/each}
	</ul>
	{#if archivedAgents.data?.length}
		<a
			href="/agents?archived=true"
			class="flex items-center gap-2 self-start text-sm text-muted-foreground hover:text-foreground hover:underline"
			data-testid="library-archived"
		>
			<Archive class="size-4" />{t('library.archived', { count: archivedAgents.data.length })}
		</a>
	{/if}
</div>
