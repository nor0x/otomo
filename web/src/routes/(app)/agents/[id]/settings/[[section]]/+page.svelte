<script lang="ts">
	import { untrack } from 'svelte';
	import { ArrowLeft } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { beforeNavigate, goto } from '$app/navigation';
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import IssueList from '#lib/components/agents/issue-list.svelte';
	import SectionGeneral from '#lib/components/agents/section-general.svelte';
	import SectionInstructions from '#lib/components/agents/section-instructions.svelte';
	import SectionModel from '#lib/components/agents/section-model.svelte';
	import SectionHarness from '#lib/components/agents/section-harness.svelte';
	import SectionTools from '#lib/components/agents/section-tools.svelte';
	import SectionSandbox from '#lib/components/agents/section-sandbox.svelte';
	import SectionSkills from '#lib/components/agents/section-skills.svelte';
	import SectionMcp from '#lib/components/agents/section-mcp.svelte';
	import SectionKnowledge from '#lib/components/agents/section-knowledge.svelte';
	import SectionOutput from '#lib/components/agents/section-output.svelte';
	import SectionLimits from '#lib/components/agents/section-limits.svelte';
	import SectionDelegation from '#lib/components/agents/section-delegation.svelte';
	import SectionHistory from '#lib/components/agents/section-history.svelte';
	import SectionJobs from '#lib/components/agents/section-jobs.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import {
		cloneConfig,
		fullAppearance,
		getAgent,
		isValidSlug,
		queryKeys,
		sameJson,
		saveConfig,
		sectionOf,
		updateAgent,
		validateConfig,
		visibleSections,
		type Agent,
		type AgentAppearance,
		type AgentConfig,
		type ConfigIssue,
		type SectionId
	} from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { session } from '#lib/state/session.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The agent editor (spec 05 §7): one draft across all sections, saved as a new version.

	interface Draft {
		name: string;
		slug: string;
		description: string;
		appearance: AgentAppearance;
		config: AgentConfig;
	}

	const queryClient = useQueryClient();
	refreshAgentsOnEvents(queryClient);

	const id = $derived(page.params.id ?? '');
	const agentQuery = createQuery(() => ({
		queryKey: queryKeys.agent(id),
		queryFn: () => getAgent(id)
	}));

	const visible = $derived(visibleSections(session.meta?.features));
	const section = $derived<SectionId>(
		visible.includes(page.params.section as SectionId)
			? (page.params.section as SectionId)
			: 'general'
	);

	let agent = $state<Agent | null>(null);
	let etag = $state('');
	let base = $state<Draft | null>(null);
	let draft = $state<Draft | null>(null);
	let changeNote = $state('');
	let saving = $state(false);
	let conflict = $state(false);
	let serverErrors = $state<ConfigIssue[]>([]);
	let errors = $state<ConfigIssue[]>([]);
	let warnings = $state<ConfigIssue[]>([]);

	function snapshot(a: Agent): Draft {
		return {
			name: a.name,
			slug: a.slug,
			description: a.description,
			appearance: fullAppearance(a.appearance),
			config: cloneConfig(a.currentVersion.config)
		};
	}

	function apply(result: { agent: Agent; etag: string }) {
		agent = result.agent;
		etag = result.etag;
		base = snapshot(result.agent);
		draft = snapshot(result.agent);
		changeNote = '';
		conflict = false;
		serverErrors = [];
		queryClient.setQueryData(queryKeys.agent(result.agent.id), result);
	}

	const generalDirty = $derived(
		!!draft &&
			!!base &&
			!sameJson(
				[draft.name, draft.slug, draft.description, draft.appearance],
				[base.name, base.slug, base.description, base.appearance]
			)
	);
	const configDirty = $derived(!!draft && !!base && !sameJson(draft.config, base.config));
	const dirty = $derived(generalDirty || configDirty);

	// Take fresh server data while there is nothing unsaved; with unsaved edits the old ETag makes saving fail with
	// a conflict instead of silently dropping the other change.
	$effect(() => {
		const data = agentQuery.data;
		if (!data) return;
		untrack(() => {
			if (data.etag === etag && agent?.id === data.agent.id) return;
			if (!agent || agent.id !== data.agent.id || !dirty) apply(data);
			else conflict = true;
		});
	});

	// Inline validation, debounced.
	$effect(() => {
		const config = draft?.config;
		if (!config) return;
		const json = JSON.stringify(config);
		const timer = setTimeout(() => {
			validateConfig(JSON.parse(json) as AgentConfig).then(
				(result) => {
					if (draft && JSON.stringify(draft.config) === json) {
						errors = result.errors;
						warnings = result.warnings;
					}
				},
				() => {}
			);
		}, 300);
		return () => clearTimeout(timer);
	});

	// Name and slug are checked here; the config is checked by the server.
	const clientErrors = $derived.by(() => {
		const list: ConfigIssue[] = [];
		if (draft && !draft.name.trim())
			list.push({ field: 'name', code: 'invalid_name', message: t('agents.general.nameRequired') });
		if (draft && !isValidSlug(draft.slug.trim()))
			list.push({ field: 'slug', code: 'invalid_slug', message: t('agents.general.slugHint') });
		return list;
	});
	const allErrors = $derived([...clientErrors, ...errors, ...serverErrors]);
	const generalErrors = $derived.by(() => {
		const byField: Record<string, string[]> = {};
		for (const issue of [...clientErrors, ...serverErrors]) {
			if (['name', 'slug', 'description', 'appearance'].includes(issue.field)) {
				(byField[issue.field] ??= []).push(issue.message);
			}
		}
		return byField;
	});
	const errorCount = (id: SectionId) => allErrors.filter((e) => sectionOf(e.field) === id).length;

	async function save() {
		if (!draft || !agent) return;
		saving = true;
		serverErrors = [];
		try {
			let result = { agent, etag };
			if (generalDirty) {
				result = await updateAgent(agent.id, result.etag, {
					name: draft.name.trim(),
					slug: draft.slug.trim(),
					description: draft.description.trim(),
					appearance: draft.appearance
				});
			}
			const savedConfig = configDirty;
			if (savedConfig) result = await saveConfig(agent.id, result.etag, draft.config, changeNote);
			apply(result);
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			toast.success(
				savedConfig
					? t('agents.editor.saved', { number: result.agent.currentVersion.number })
					: t('agents.editor.save')
			);
		} catch (e) {
			if (e instanceof ApiError && e.status === 412) {
				conflict = true;
			} else if (e instanceof ApiError && Object.keys(e.errors).length) {
				serverErrors = Object.entries(e.errors).flatMap(([field, messages]) =>
					messages.map((message) => ({ field, code: e.errorCode, message }))
				);
				toast.error(e.message);
			} else {
				toast.error(e instanceof Error ? e.message : String(e));
			}
		} finally {
			saving = false;
		}
	}

	function discard() {
		if (base) draft = structuredClone($state.snapshot(base));
		changeNote = '';
		serverErrors = [];
	}

	async function reload() {
		conflict = false;
		const fresh = await getAgent(id);
		apply(fresh);
	}

	// Unsaved-changes guard. Section switches keep the draft, so only leaving the editor asks.
	let leaving = false;
	let discardOpen = $state(false);
	let pending = $state<URL | null>(null);

	beforeNavigate((navigation) => {
		if (!dirty || leaving) return;
		if (navigation.to?.route.id === page.route.id && navigation.to?.params?.id === id) return;
		navigation.cancel();
		if (navigation.type !== 'leave' && navigation.to) {
			pending = navigation.to.url;
			discardOpen = true;
		}
	});

	async function leave() {
		discardOpen = false;
		leaving = true;
		if (pending) await goto(pending);
		leaving = false;
	}
</script>

<svelte:head>
	{#if agent}<title>{t('agents.editor.title', { name: agent.name })}</title>{/if}
</svelte:head>

{#if agentQuery.isError && !agent}
	<PageHeader title={t('nav.agents')} />
	<p role="alert" class="p-6 text-sm text-destructive">{agentQuery.error?.message}</p>
{:else if agent && draft}
	<PageHeader title={agent.name}>
		{#snippet actions()}
			<div class="flex items-center gap-3">
				<AgentStatus status={agent!.status} />
				<span class="text-xs text-muted-foreground">
					{t('agents.editor.version', { number: agent!.currentVersion.number })}
				</span>
			</div>
		{/snippet}
	</PageHeader>

	<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6 md:flex-row md:gap-8">
		<nav aria-label={t('agents.editor.sections')} class="shrink-0 md:w-56">
			<a
				href="/agents"
				class="mb-3 hidden items-center gap-1 text-sm text-muted-foreground hover:text-foreground md:flex"
			>
				<ArrowLeft class="size-4" />{t('nav.agents')}
			</a>
			<div class="mb-3 hidden items-center gap-2 md:flex">
				<AgentAvatar seed={draft.appearance.avatarSeed} agentId={agent.id} size={28} />
				<span class="truncate text-sm font-medium">{draft.name}</span>
			</div>
			<ul class="flex gap-1 overflow-x-auto md:flex-col">
				{#each visible as id (id)}
					{@const count = errorCount(id)}
					<li>
						<a
							href="/agents/{agent.id}/settings{id === 'general' ? '' : `/${id}`}"
							aria-current={section === id ? 'page' : undefined}
							class={cn(
								'flex items-center justify-between gap-2 rounded-md px-3 py-1.5 text-sm whitespace-nowrap',
								section === id ? 'bg-accent text-accent-foreground' : 'hover:bg-muted'
							)}
						>
							{t(`agents.section.${id}`)}
							{#if count}
								<span
									class="rounded-full bg-destructive px-1.5 text-xs text-destructive-foreground"
								>
									{count}
								</span>
							{/if}
						</a>
					</li>
				{/each}
			</ul>
		</nav>

		<div class="flex min-w-0 flex-1 flex-col gap-4">
			<h2 class="text-lg font-semibold">{t(`agents.section.${section}`)}</h2>
			{#if conflict}
				<div
					role="alert"
					class="flex flex-wrap items-center gap-3 rounded-md border border-destructive/50 bg-destructive/10 p-3 text-sm"
				>
					<span class="flex-1">{t('agents.editor.conflict')}</span>
					<Button size="sm" variant="outline" onclick={reload}>{t('agents.editor.reload')}</Button>
				</div>
			{/if}
			{#if section === 'general'}
				<SectionGeneral
					{agent}
					bind:name={draft.name}
					bind:slug={draft.slug}
					bind:description={draft.description}
					bind:appearance={draft.appearance}
					fieldErrors={generalErrors}
					onleave={() => (leaving = true)}
				/>
			{:else if section === 'instructions'}
				<SectionInstructions bind:config={draft.config} agentName={draft.name} issues={allErrors} />
			{:else if section === 'model'}
				<SectionModel bind:config={draft.config} errors={allErrors} {warnings} />
			{:else if section === 'harness'}
				<SectionHarness
					bind:config={draft.config}
					agentId={agent.id}
					savedExternal={agent.currentVersion.config.harness.kind === 'ExternalCli'}
					errors={allErrors}
					{warnings}
				/>
			{:else if section === 'tools'}
				<SectionTools
					bind:config={draft.config}
					agentId={agent.id}
					sandboxAvailable={visible.includes('sandbox')}
					approvals={session.meta?.features.approvals === 'available'}
					errors={allErrors}
					{warnings}
				/>
			{:else if section === 'skills'}
				<SectionSkills bind:config={draft.config} errors={allErrors} {warnings} />
			{:else if section === 'mcp'}
				<SectionMcp
					bind:config={draft.config}
					approvals={session.meta?.features.approvals === 'available'}
					errors={allErrors}
					{warnings}
				/>
			{:else if section === 'knowledge'}
				<SectionKnowledge bind:config={draft.config} errors={allErrors} {warnings} />
			{:else if section === 'output'}
				<SectionOutput bind:config={draft.config} errors={allErrors} {warnings} />
			{:else if section === 'sandbox'}
				<SectionSandbox
					bind:config={draft.config}
					agentId={agent.id}
					savedEnabled={agent.currentVersion.config.sandbox.enabled}
					errors={allErrors}
					{warnings}
				/>
			{:else if section === 'delegation'}
				<SectionDelegation
					bind:config={draft.config}
					agentId={agent.id}
					errors={allErrors}
					{warnings}
				/>
			{:else if section === 'limits'}
				<SectionLimits bind:config={draft.config} errors={allErrors} />
			{:else if section === 'jobs'}
				<SectionJobs agentId={agent.id} />
			{:else if section === 'history'}
				<SectionHistory {agent} {dirty} onrestored={apply} />
			{/if}
			{#if section !== 'history' && section !== 'jobs' && warnings.length}
				<details class="rounded-md border p-3 text-sm">
					<summary class="cursor-pointer font-medium">
						{t('agents.editor.warnings')} ({warnings.length})
					</summary>
					<div class="mt-2 flex flex-col gap-1"><IssueList issues={warnings} warning /></div>
				</details>
			{/if}
		</div>
	</div>

	{#if dirty}
		<div
			class="sticky bottom-0 z-30 border-t bg-surface/95 pb-[env(safe-area-inset-bottom)] backdrop-blur"
			data-testid="save-bar"
		>
			<div class="mx-auto flex max-w-6xl flex-col gap-2 p-3 sm:px-6">
				{#if allErrors.length}
					<div class="flex flex-col gap-0.5 text-xs text-destructive" role="alert">
						<span class="font-medium">{t('agents.editor.errors')}</span>
						{#each allErrors as issue (`${issue.field}:${issue.code}:${issue.message}`)}
							<a
								href="/agents/{agent.id}/settings/{sectionOf(issue.field)}"
								class="hover:underline"
							>
								{issue.message}
							</a>
						{/each}
					</div>
				{/if}
				<div class="flex flex-wrap items-center gap-2">
					<span class="text-sm font-medium">{t('agents.editor.unsaved')}</span>
					{#if configDirty}
						<Input
							class="min-w-40 flex-1"
							placeholder={t('agents.editor.changeNote')}
							aria-label={t('agents.editor.changeNote')}
							maxlength={200}
							bind:value={changeNote}
						/>
					{:else}
						<span class="flex-1"></span>
					{/if}
					<Button variant="ghost" onclick={discard} disabled={saving}>
						{t('agents.editor.discard')}
					</Button>
					<Button
						onclick={save}
						disabled={saving || errors.length + clientErrors.length > 0 || conflict}
					>
						{saving ? t('agents.editor.saving') : t('agents.editor.save')}
					</Button>
				</div>
			</div>
		</div>
	{/if}
{:else}
	<p class="p-6 text-sm text-muted-foreground">{t('common.loading')}</p>
{/if}

<Dialog bind:open={discardOpen} title={t('agents.editor.discardTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('agents.editor.discardTitle')}</h2>
		<p class="text-sm">{t('agents.editor.discardBody')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (discardOpen = false)}>
				{t('agents.editor.keepEditing')}
			</Button>
			<Button variant="destructive" onclick={leave}>{t('agents.editor.discard')}</Button>
		</div>
	</div>
</Dialog>
