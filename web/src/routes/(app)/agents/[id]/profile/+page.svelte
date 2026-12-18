<script lang="ts">
	import type { Snippet } from 'svelte';
	import { Check, Plus } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import {
		fullAppearance,
		getAgentProfile,
		queryKeys,
		saveConfig,
		updateAgent,
		type Agent,
		type AgentConfig,
		type AgentProfile
	} from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { listKnowledgeBases, knowledgeQueryKeys } from '#lib/api/knowledge.ts';
	import type { KnowledgeBaseWithEtag } from '#lib/api/knowledge.ts';
	import { listSkills, skillQueryKeys } from '#lib/api/skills.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AvatarPickerDialog from '#lib/avatars/avatar-picker-dialog.svelte';
	import { effectiveSeed } from '#lib/avatars/seeds.ts';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import NewKnowledgeBaseDialog from '#lib/components/knowledge/new-knowledge-base-dialog.svelte';
	import ProfilePicker from '#lib/components/profile/profile-picker.svelte';
	import type { PickItem } from '#lib/components/profile/pick-item.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { ago } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { onDestroy } from 'svelte';

	// The agent's profile (spec 23 §7.4): who it is and what it knows, can and makes, its routines, who it works with
	// and its computer. Quick changes save a new agent version with a change note through the config endpoint, with
	// the ETag the profile was loaded with: a change made elsewhere meanwhile shows the conflict message.

	const id = $derived(page.params.id ?? '');
	const queryClient = useQueryClient();
	const profileQuery = createQuery(() => ({
		queryKey: queryKeys.profile(id),
		queryFn: () => getAgentProfile(id),
		enabled: !!id
	}));
	const profile = $derived(profileQuery.data?.profile);
	const agent = $derived(profile?.agent as Agent | undefined);

	// Refreshed on the agent's events (`agent.updated` invalidates the whole `['agent', id]` prefix already).
	try {
		const hub = useHub();
		const refresh = (event: { data: { agentId?: string | null } }) => {
			if (!event.data.agentId || event.data.agentId === id) {
				void queryClient.invalidateQueries({ queryKey: queryKeys.profile(id) });
			}
		};
		const offs = ['agent.status', 'artifact.published', 'job.run', 'job.updated'].map((name) =>
			hub.on<{ agentId?: string | null }>(name, refresh)
		);
		onDestroy(() => offs.forEach((off) => off()));
	} catch {
		// no hub outside the app shell
	}

	let conflict = $state(false);
	let busy = $state(false);

	/** Saves a quick change with the ETag of the profile as it was when the user started the change. */
	async function change(
		etag: string,
		config: AgentConfig,
		mutate: (config: AgentConfig) => AgentConfig,
		note: string
	): Promise<boolean> {
		busy = true;
		try {
			const saved = await saveConfig(id, etag, mutate(structuredClone(config)), note);
			queryClient.setQueryData(queryKeys.agent(id), saved);
			await queryClient.invalidateQueries({ queryKey: ['agent', id] });
			toast.success(t('profile.saved', { number: saved.agent.currentVersion.number }));
			return true;
		} catch (error) {
			if (error instanceof ApiError && error.status === 412) conflict = true;
			else toast.error(error instanceof ApiError ? error.message : String(error));
			return false;
		} finally {
			busy = false;
		}
	}

	async function reload() {
		conflict = false;
		await queryClient.invalidateQueries({ queryKey: ['agent', id] });
	}

	// The state a dialog started from: its ETag and config stay as they were when it opened.
	type Snapshot = { etag: string; config: AgentConfig };
	function snapshot(): Snapshot | null {
		const data = profileQuery.data;
		return data
			? { etag: data.etag, config: data.profile.agent.currentVersion.config as AgentConfig }
			: null;
	}

	// Give skill.
	let skillOpen = $state(false);
	let skillFrom = $state.raw<Snapshot | null>(null);
	const skills = createQuery(() => ({
		queryKey: skillQueryKeys.all,
		queryFn: listSkills,
		enabled: skillOpen
	}));
	const skillItems = $derived<PickItem[]>(
		(skills.data ?? [])
			.filter((s) => s.enabled && !skillFrom?.config.skillIds.includes(s.id))
			.map((s) => ({ id: s.id, name: s.name, description: s.description }))
	);
	function openSkills() {
		skillFrom = snapshot();
		skillOpen = true;
	}
	async function giveSkill(item: PickItem) {
		if (!skillFrom) return;
		const ok = await change(
			skillFrom.etag,
			skillFrom.config,
			(c) => ({ ...c, skillIds: [...c.skillIds, item.id] }),
			t('profile.note.skill', { name: item.name })
		);
		if (ok || conflict) skillOpen = false;
	}

	// Teach.
	let teachOpen = $state(false);
	let teachFrom = $state.raw<Snapshot | null>(null);
	let newBaseOpen = $state(false);
	const bases = createQuery(() => ({
		queryKey: knowledgeQueryKeys.all,
		queryFn: listKnowledgeBases,
		enabled: teachOpen
	}));
	const baseItems = $derived<PickItem[]>(
		(bases.data ?? [])
			.filter((b) => !teachFrom?.config.knowledge.knowledgeBaseIds.includes(b.id))
			.map((b) => ({ id: b.id, name: b.name, description: b.description }))
	);
	function openTeach() {
		teachFrom = snapshot();
		teachOpen = true;
	}
	async function teach(item: PickItem) {
		if (!teachFrom) return;
		const ok = await change(
			teachFrom.etag,
			teachFrom.config,
			(c) => ({
				...c,
				knowledge: { ...c.knowledge, knowledgeBaseIds: [...c.knowledge.knowledgeBaseIds, item.id] }
			}),
			t('profile.note.knowledge', { name: item.name })
		);
		if (ok || conflict) teachOpen = false;
	}
	function created(result: KnowledgeBaseWithEtag) {
		newBaseOpen = false;
		void teach({ id: result.base.id, name: result.base.name });
	}

	// Knows its colleagues (spec 23 §6.7).
	async function setColleagues(enabled: boolean) {
		const from = snapshot();
		if (!from) return;
		await change(
			from.etag,
			from.config,
			(c) => ({ ...c, colleagues: { enabled } }),
			t(enabled ? 'profile.note.colleaguesOn' : 'profile.note.colleaguesOff')
		);
	}

	// Change look.
	let lookOpen = $state(false);
	let lookEtag = '';
	function openLook() {
		lookEtag = profileQuery.data?.etag ?? '';
		lookOpen = true;
	}
	async function saveLook(look: { avatarSeed: string; color: string }) {
		if (!agent) return;
		busy = true;
		try {
			await updateAgent(id, lookEtag, {
				name: agent.name,
				slug: agent.slug,
				description: agent.description,
				appearance: { ...fullAppearance(agent.appearance), ...look }
			});
			await queryClient.invalidateQueries({ queryKey: ['agent', id] });
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
		} catch (error) {
			if (error instanceof ApiError && error.status === 412) conflict = true;
			else toast.error(error instanceof ApiError ? error.message : String(error));
		} finally {
			busy = false;
		}
	}

	const toolLabel = (group: string) => t(`profile.tool.${group}` as MessageKey);
	const settings = (section: string) =>
		`/agents/${id}/settings${section === 'general' ? '' : `/${section}`}`;
	const enabledTools = $derived(profile?.can.toolGroups.filter((g) => g.enabled) ?? []);

	function modelLine(p: AgentProfile): string {
		const harness = t(`agents.harness.${p.harness}`);
		return p.model ? `${p.model.displayName} · ${harness}` : harness;
	}
</script>

<svelte:head>
	{#if agent}<title>{t('profile.title', { name: agent.name })}</title>{/if}
</svelte:head>

{#snippet block(label: MessageKey, testid: string, body: Snippet, action?: Snippet)}
	<section
		class="grid gap-2 border-t py-4 sm:grid-cols-[9rem_1fr_auto] sm:gap-4"
		data-testid={testid}
	>
		<h2 class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">{t(label)}</h2>
		<div class="flex min-w-0 flex-col gap-1 text-sm">{@render body()}</div>
		<div class="flex flex-wrap items-start gap-2">{@render action?.()}</div>
	</section>
{/snippet}

{#if profileQuery.isError}
	<p role="alert" class="p-6 text-sm text-destructive">{profileQuery.error?.message}</p>
{:else if profile && agent}
	<div class="mx-auto flex max-w-4xl flex-col p-4 sm:p-6" data-testid="agent-profile">
		{#if conflict}
			<div
				role="alert"
				class="mb-4 flex items-center gap-3 rounded-md border border-destructive/50 bg-destructive/10 p-3 text-sm"
				data-testid="profile-conflict"
			>
				<span class="flex-1">{t('profile.conflict')}</span>
				<Button size="sm" variant="outline" onclick={reload}>{t('profile.reload')}</Button>
			</div>
		{/if}

		<div class="flex flex-col items-center gap-4 pb-6 sm:flex-row sm:items-center sm:gap-8">
			<AgentAvatar
				seed={agent.appearance.avatarSeed}
				agentId={agent.id}
				size={160}
				expression={agentLife.expressionOf(agent)}
				reaction={agentLife.reactions.get(agent.id)}
				gaze="pointer"
				interactive
			/>
			<div class="flex min-w-0 flex-col items-center gap-1 sm:items-start">
				<p class="text-2xl font-semibold">
					{agent.name}
					<span class="text-base font-normal text-muted-foreground">@{agent.slug}</span>
				</p>
				{#if agent.description}
					<p class="text-muted-foreground">{agent.description}</p>
				{/if}
				<div class="mt-2 flex flex-wrap items-center gap-3 text-sm">
					<Button variant="outline" size="sm" onclick={openLook} data-testid="profile-change-look">
						{t('profile.changeLook')}
					</Button>
					<a
						href={settings('model')}
						class="text-muted-foreground hover:text-foreground"
						data-testid="profile-model"
					>
						{modelLine(profile)}
					</a>
				</div>
			</div>
		</div>

		{#snippet knowsBody()}
			{#if profile!.knows.knowledgeBases.length === 0}
				<p class="text-muted-foreground">{t('profile.knows.none')}</p>
			{:else}
				<p>
					{#each profile!.knows.knowledgeBases as kb, i (kb.id)}
						{#if i > 0}<span class="text-muted-foreground"> · </span>{/if}
						<a href="/knowledge/{kb.id}" class="hover:underline">{kb.name}</a>
						<span class="text-muted-foreground">
							({t('profile.knows.docs', { count: kb.documentCount })})
						</span>
					{/each}
				</p>
				{#if profile!.knows.autoRetrieve}
					<p class="flex items-center gap-1 text-muted-foreground">
						{t('profile.knows.autoRetrieve')}<Check class="size-4" />
					</p>
				{/if}
			{/if}
		{/snippet}
		{#snippet knowsAction()}
			<Button variant="outline" size="sm" onclick={openTeach} data-testid="profile-teach">
				<Plus />{t('profile.teach')}
			</Button>
		{/snippet}
		{@render block('profile.knows', 'profile-knows', knowsBody, knowsAction)}

		{#snippet canBody()}
			<p>
				<span class="text-muted-foreground">{t('profile.can.skills')}</span>
				{#if profile!.can.skills.length === 0}
					<span class="text-muted-foreground">{t('profile.none')}</span>
				{:else}
					{#each profile!.can.skills as skill, i (skill.id)}
						{#if i > 0}<span class="text-muted-foreground"> · </span>{/if}
						<a href="/skills/{skill.id}" class="hover:underline" data-testid="profile-skill">
							{skill.name}
						</a>
					{/each}
				{/if}
			</p>
			<p>
				<span class="text-muted-foreground">{t('profile.can.tools')}</span>
				{enabledTools.length
					? enabledTools.map((g) => toolLabel(g.group)).join(' ')
					: t('profile.none')}
			</p>
			{#if profile!.can.mcpServers.length}
				<p>
					<span class="text-muted-foreground">{t('profile.can.mcp')}</span>
					{profile!.can.mcpServers
						.map((s) => t('profile.can.mcpServer', { name: s.name, count: s.toolCount }))
						.join(' · ')}
				</p>
			{/if}
		{/snippet}
		{#snippet canAction()}
			<Button variant="outline" size="sm" onclick={openSkills} data-testid="profile-give-skill">
				<Plus />{t('profile.giveSkill')}
			</Button>
		{/snippet}
		{@render block('profile.can', 'profile-can', canBody, canAction)}

		{#snippet makesBody()}
			<p>
				{#if profile!.makes.outputType}
					{profile!.makes.outputType.name}
				{:else}
					<span class="text-muted-foreground">{t('profile.makes.noOutputType')}</span>
				{/if}
				{#if profile!.makes.recentArtifacts.length}
					<span class="text-muted-foreground"> → {t('profile.makes.latest')}</span>
					{#each profile!.makes.recentArtifacts as artifact, i (artifact.id)}
						{#if i > 0}<span class="text-muted-foreground"> · </span>{/if}
						<a href="/artifacts/{artifact.id}" class="hover:underline">“{artifact.title}”</a>
					{/each}
				{/if}
			</p>
		{/snippet}
		{#snippet makesAction()}
			{#if profile!.makes.artifactCount > 0}
				<Button variant="ghost" size="sm" href="/artifacts?agent={id}">
					{t('profile.makes.seeAll', { count: profile!.makes.artifactCount })}
				</Button>
			{/if}
		{/snippet}
		{@render block('profile.makes', 'profile-makes', makesBody, makesAction)}

		{#snippet routinesBody()}
			{#if profile!.routines.length === 0}
				<p class="text-muted-foreground">{t('profile.routines.none')}</p>
			{:else}
				{#each profile!.routines as routine (routine.id)}
					<p>
						<a href="/jobs/{routine.id}" class="hover:underline">{routine.name}</a>
						<span class="text-muted-foreground">
							·
							{#if !routine.enabled}
								{t('profile.routines.paused')}
							{:else if routine.nextFireAt}
								{t('profile.routines.next', { time: ago(routine.nextFireAt) })}
							{:else}
								{t('profile.routines.noSchedule')}
							{/if}
							{#if routine.lastRunStatus}
								· {t(`jobs.runStatus.${routine.lastRunStatus}`)}
							{/if}
						</span>
					</p>
				{/each}
			{/if}
		{/snippet}
		{#snippet routinesAction()}
			<Button
				variant="outline"
				size="sm"
				href="/jobs/new?agentId={id}"
				data-testid="profile-routine"
			>
				<Plus />{t('profile.routine')}
			</Button>
		{/snippet}
		{@render block('profile.routines', 'profile-routines', routinesBody, routinesAction)}

		{#snippet worksBody()}
			{#if profile!.worksWith.recent.length}
				<ul class="flex flex-wrap gap-3">
					{#each profile!.worksWith.recent as colleague (colleague.agentId)}
						<li>
							<a
								href="/agents/{colleague.agentId}/profile"
								class="flex items-center gap-1.5 hover:underline"
								data-testid="profile-colleague"
							>
								<AgentAvatar
									seed={colleague.avatarSeed}
									agentId={colleague.agentId}
									size={24}
									mode="static"
								/>
								{colleague.name}
								<span class="text-muted-foreground">
									×{colleague.mentions + colleague.delegations}
								</span>
							</a>
						</li>
					{/each}
				</ul>
			{:else}
				<p class="text-muted-foreground">{t('profile.worksWith.none')}</p>
			{/if}
			<p class="text-muted-foreground">
				{profile!.worksWith.delegation.enabled
					? t('profile.worksWith.delegates')
					: t('profile.worksWith.noDelegation')}
			</p>
			<label class="flex w-fit items-center gap-2">
				<input
					type="checkbox"
					class="accent-primary"
					checked={profile!.worksWith.colleaguesEnabled}
					disabled={busy}
					onchange={(e) => setColleagues(e.currentTarget.checked)}
					data-testid="profile-colleagues"
				/>
				{t('profile.worksWith.colleagues')}
			</label>
		{/snippet}
		{#snippet worksAction()}
			<Button variant="ghost" size="sm" href={settings('delegation')}>{t('profile.edit')}</Button>
		{/snippet}
		{@render block('profile.worksWith', 'profile-works-with', worksBody, worksAction)}

		{#snippet computerBody()}
			<p>
				{#if profile!.computer.sandbox}
					{t('profile.computer.sandbox', {
						status: t(`sandbox.status.${profile!.computer.sandbox.status ?? 'None'}`),
						template: profile!.computer.sandbox.templateName
					})}
				{:else}
					<span class="text-muted-foreground">{t('profile.computer.none')}</span>
				{/if}
				<span class="text-muted-foreground">
					· {t(`profile.browser.${profile!.computer.browserMode}`)}
				</span>
			</p>
		{/snippet}
		{#snippet computerAction()}
			{#if profile!.computer.sandbox}
				<Button variant="outline" size="sm" href="/agents/{id}/computer">
					{t('profile.open')}
				</Button>
			{:else}
				<Button variant="ghost" size="sm" href={settings('sandbox')}>{t('profile.edit')}</Button>
			{/if}
		{/snippet}
		{@render block('profile.computer', 'profile-computer', computerBody, computerAction)}

		<p class="border-t pt-4 text-xs text-muted-foreground" data-testid="profile-stats">
			{t('profile.stats', {
				threads: profile.stats.threads,
				runs: profile.stats.runs7d
			})}
		</p>
	</div>

	<ProfilePicker
		bind:open={skillOpen}
		title={t('profile.giveSkillTitle', { name: agent.name })}
		items={skillItems}
		loading={skills.isPending}
		{busy}
		empty={t('profile.noSkills')}
		onpick={giveSkill}
	/>
	<ProfilePicker
		bind:open={teachOpen}
		title={t('profile.teachTitle', { name: agent.name })}
		items={baseItems}
		loading={bases.isPending}
		{busy}
		empty={t('profile.noBases')}
		onpick={teach}
	>
		{#snippet footer()}
			<Button variant="outline" size="sm" onclick={() => (newBaseOpen = true)}>
				<Plus />{t('profile.newBase')}
			</Button>
		{/snippet}
	</ProfilePicker>
	<NewKnowledgeBaseDialog bind:open={newBaseOpen} oncreated={created} />
	<AvatarPickerDialog
		bind:open={lookOpen}
		seed={effectiveSeed(agent.appearance.avatarSeed, agent.id)}
		agentId={agent.id}
		onsave={saveLook}
	/>
{:else}
	<p class="p-6 text-sm text-muted-foreground">{t('common.loading')}</p>
{/if}
