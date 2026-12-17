<script lang="ts">
	import { FileStack, Pin, Search } from '@lucide/svelte';
	import { createInfiniteQuery, createQuery } from '@tanstack/svelte-query';
	import {
		artifactQueryKeys,
		listArtifacts,
		outputKinds,
		type ArtifactFilter,
		type OutputKind
	} from '#lib/api/artifacts.ts';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import { followArtifactEvents } from '#lib/artifacts/events.svelte.ts';
	import { kindIcons } from '#lib/artifacts/kinds.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { ago } from '#lib/i18n/format.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AgentFilterControl from '#lib/components/library/agent-filter-control.svelte';
	import { useAgentFilter } from '#lib/components/library/agent-filter.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// The artifacts of all agents (spec 14 §7): a gallery with filters (agent, kind, pinned, archived) and a title search.
	// A Library page (spec 23 §7.7): every card shows its maker's face, and the agent filter is `?agent=`.

	followArtifactEvents();

	const agentFilter = useAgentFilter();
	const agentId = $derived(agentFilter.id);
	let kind = $state<OutputKind | ''>('');
	let pinned = $state(false);
	let archived = $state(false);
	let search = $state('');
	let q = $state('');

	// The search waits until typing pauses.
	$effect(() => {
		const value = search.trim();
		const timer = setTimeout(() => (q = value), 250);
		return () => clearTimeout(timer);
	});

	const agents = createQuery(() => ({ queryKey: queryKeys.agents(), queryFn: () => listAgents() }));
	const agentOf = $derived(new Map((agents.data ?? []).map((a) => [a.id, a])));

	const filter = $derived<ArtifactFilter>({
		agentId: agentId || undefined,
		kind: kind || undefined,
		pinned: pinned || undefined,
		archived,
		q: q || undefined
	});
	const artifacts = createInfiniteQuery(() => ({
		queryKey: artifactQueryKeys.list(filter),
		queryFn: ({ pageParam }) => listArtifacts(filter, pageParam, 48),
		initialPageParam: undefined as string | undefined,
		getNextPageParam: (page) => page.nextCursor ?? undefined
	}));
	const items = $derived(artifacts.data?.pages.flatMap((p) => p.items) ?? []);
	const filtered = $derived(!!(agentId || kind || pinned || archived || q));
</script>

<PageHeader title={t('nav.artifacts')} library />

<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6">
	<div class="flex flex-wrap items-center gap-2">
		<div class="relative w-full max-w-xs">
			<Search class="absolute top-2.5 left-2.5 size-4 text-muted-foreground" />
			<Input
				class="pl-8"
				type="search"
				placeholder={t('artifacts.gallery.search')}
				aria-label={t('artifacts.gallery.search')}
				bind:value={search}
			/>
		</div>
		<AgentFilterControl agents={agents.data} value={agentId} onchange={agentFilter.set} />
		<select
			class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
			aria-label={t('artifacts.gallery.kind')}
			bind:value={kind}
		>
			<option value="">{t('artifacts.gallery.allKinds')}</option>
			{#each outputKinds as k (k)}
				<option value={k}>{t(`artifacts.kind.${k}`)}</option>
			{/each}
		</select>
		<label class="flex items-center gap-1.5 text-sm">
			<input type="checkbox" bind:checked={pinned} />{t('artifacts.gallery.pinned')}
		</label>
		<label class="flex items-center gap-1.5 text-sm">
			<input type="checkbox" bind:checked={archived} />{t('artifacts.gallery.archived')}
		</label>
	</div>

	{#if artifacts.isError}
		<p role="alert" class="text-sm text-destructive">{artifacts.error?.message}</p>
	{:else if artifacts.isSuccess && items.length === 0}
		{#if filtered}
			<p class="text-sm text-muted-foreground">{t('artifacts.gallery.noMatch')}</p>
		{:else}
			<EmptyState
				icon={FileStack}
				title={t('artifacts.gallery.emptyTitle')}
				body={t('artifacts.gallery.emptyBody')}
			/>
		{/if}
	{:else if artifacts.data}
		<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
			{#each items as artifact (artifact.id)}
				{@const Icon = kindIcons[artifact.kind]}
				{@const maker = agentOf.get(artifact.agentId)}
				<li>
					<a
						href="/artifacts/{artifact.id}"
						class="block h-full"
						data-testid="artifact-gallery-card"
						data-kind={artifact.kind}
					>
						<Card class="flex h-full flex-col gap-2 p-4 transition-colors hover:bg-muted/40">
							<div class="flex items-start gap-2">
								<Icon class="mt-0.5 size-4 shrink-0 text-muted-foreground" />
								<span class="min-w-0 flex-1 font-medium break-words">{artifact.title}</span>
								{#if artifact.pinned}
									<Pin
										class="size-3.5 shrink-0 text-muted-foreground"
										aria-label={t('artifacts.pinned')}
									/>
								{/if}
							</div>
							<div
								class="mt-auto flex flex-wrap items-center gap-x-3 text-xs text-muted-foreground"
							>
								<span>{t(`artifacts.kind.${artifact.kind}`)}</span>
								{#if maker}
									<span class="flex items-center gap-1" data-testid="artifact-maker">
										<AgentAvatar
											seed={maker.appearance.avatarSeed}
											agentId={maker.id}
											size={16}
											mode="static"
										/>
										{maker.name}
									</span>
								{/if}
								<span>
									{t('artifacts.version.option', { number: artifact.currentVersion?.number ?? 0 })}
								</span>
								<span>{ago(artifact.updatedAt)}</span>
								{#if artifact.archived}<Badge>{t('artifacts.archivedBadge')}</Badge>{/if}
							</div>
						</Card>
					</a>
				</li>
			{/each}
		</ul>
		{#if artifacts.hasNextPage}
			<Button
				variant="outline"
				class="self-center"
				disabled={artifacts.isFetchingNextPage}
				onclick={() => artifacts.fetchNextPage()}
			>
				{t('artifacts.gallery.more')}
			</Button>
		{/if}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>
