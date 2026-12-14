<script lang="ts">
	import { LayoutDashboard, Pencil, Plus, RotateCcw } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import type { Run } from '#lib/api/threads.ts';
	import type { WorkspaceStatus } from '#lib/api/workspace.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import AgentGrid from '#lib/components/overview/agent-grid.svelte';
	import InboxSummary from '#lib/components/overview/inbox-summary.svelte';
	import RunningNow from '#lib/components/overview/running-now.svelte';
	import UpcomingJobs from '#lib/components/overview/upcoming-jobs.svelte';
	import type { LiveAgent } from '#lib/components/overview/live-agents.svelte.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import {
		defaultLayout,
		isKnownWidget,
		layout,
		layoutLimits,
		moveBefore,
		moveWidget,
		newWidgetId,
		widgetCatalog,
		type Widget,
		type WidgetSize,
		type WidgetType
	} from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import ArtifactWidget from './widgets/artifact-widget.svelte';
	import JobStatusWidget from './widgets/job-status-widget.svelte';
	import MarkdownWidget from './widgets/markdown-widget.svelte';
	import PinnedArtifactsWidget from './widgets/pinned-artifacts-widget.svelte';
	import QuickPromptWidget from './widgets/quick-prompt-widget.svelte';
	import UsageWidget from './widgets/usage-widget.svelte';
	import WidgetConfig from './widget-config.svelte';
	import WidgetFrame from './widget-frame.svelte';
	import WidgetPicker from './widget-picker.svelte';

	// The overview dashboard (spec 20 §4.1, §6.2): the widgets of the user's `layout` preference in a 4-column grid.
	// "Edit layout" works on a draft — drag or move to reorder, resize, add, configure, remove — and "Save" writes it.
	// Widget types this client does not know are not shown but stay in the document (forward compatible).

	let {
		agents,
		runs,
		status,
		loading
	}: {
		agents: LiveAgent[];
		runs: Run[];
		status: WorkspaceStatus | undefined;
		loading: boolean;
	} = $props();

	let draft = $state<Widget[] | null>(null);
	let saving = $state(false);
	let pickerOpen = $state(false);
	let configOpen = $state(false);
	let configuring = $state<(Widget & { type: WidgetType }) | null>(null);
	let adding = $state(false);
	let dragId = $state<string | null>(null);

	const editing = $derived(draft !== null);
	const widgets = $derived(draft ?? layout.value.home.widgets);
	const shown = $derived(widgets.filter(isKnownWidget));
	const full = $derived(widgets.length >= layoutLimits.widgets);

	function edit() {
		draft = $state.snapshot(layout.value.home.widgets);
	}

	async function save() {
		if (!draft) return;
		saving = true;
		try {
			await layout.setWidgets(draft);
			draft = null;
			toast.success(t('layout.saved'), { id: 'layout-saved' });
		} catch {
			toast.error(layout.doc.error ?? t('settings.saveFailed'));
		} finally {
			saving = false;
		}
	}

	function update(id: string, change: (widget: Widget) => Widget) {
		if (draft) draft = draft.map((w) => (w.id === id ? change(w) : w));
	}

	function pick(type: WidgetType) {
		if (!draft) return;
		const widget = { id: newWidgetId(draft), type, size: widgetCatalog[type].size };
		if (widgetCatalog[type].required.length) {
			// Options it cannot do without are asked for before it goes on the dashboard.
			adding = true;
			configuring = widget;
			configOpen = true;
		} else {
			draft = [...draft, widget];
		}
	}

	function configure(widget: Widget & { type: WidgetType }) {
		adding = false;
		configuring = widget;
		configOpen = true;
	}

	function configured(widget: Widget) {
		if (!draft) return;
		draft = adding ? [...draft, widget] : draft.map((w) => (w.id === widget.id ? widget : w));
	}

	function drop(targetId: string) {
		if (!draft || !dragId || dragId === targetId) return;
		const from = shown.findIndex((w) => w.id === dragId);
		const to = shown.findIndex((w) => w.id === targetId);
		// Dropped on a later widget: it goes after it; on an earlier one: before it.
		const before = from < to ? (shown[to + 1]?.id ?? null) : targetId;
		draft = moveBefore(draft, dragId, before);
		dragId = null;
	}
</script>

<div class="flex flex-col gap-4">
	<div class="flex flex-wrap items-center justify-end gap-2" data-testid="layout-toolbar">
		{#if editing}
			<Button
				variant="outline"
				size="sm"
				disabled={full}
				title={full ? t('layout.full', { max: layoutLimits.widgets }) : undefined}
				data-testid="layout-add"
				onclick={() => (pickerOpen = true)}
			>
				<Plus />{t('layout.addWidget')}
			</Button>
			<Button
				variant="ghost"
				size="sm"
				data-testid="layout-reset"
				onclick={() => (draft = defaultLayout().home.widgets)}
			>
				<RotateCcw />{t('layout.reset')}
			</Button>
			<span class="flex-1"></span>
			<Button variant="ghost" size="sm" disabled={saving} onclick={() => (draft = null)}>
				{t('common.cancel')}
			</Button>
			<Button size="sm" disabled={saving} data-testid="layout-save" onclick={save}>
				{t('layout.save')}
			</Button>
		{:else}
			<Button variant="ghost" size="sm" data-testid="layout-edit" onclick={edit}>
				<Pencil />{t('layout.edit')}
			</Button>
		{/if}
	</div>

	{#if shown.length === 0}
		<Card>
			<EmptyState
				icon={LayoutDashboard}
				title={t('layout.empty.title')}
				body={t('layout.empty.body')}
			>
				{#if !editing}
					<Button variant="outline" onclick={edit}><Pencil />{t('layout.edit')}</Button>
				{/if}
			</EmptyState>
		</Card>
	{/if}

	<div class="grid grid-cols-1 gap-6 sm:grid-cols-4" data-testid="dashboard" data-editing={editing}>
		{#each shown as widget, index (widget.id)}
			{@const o = widget.options ?? {}}
			<WidgetFrame
				{widget}
				{editing}
				first={index === 0}
				last={index === shown.length - 1}
				configurable={widgetCatalog[widget.type].configurable}
				dragging={dragId === widget.id}
				onmove={(delta: number) => draft && (draft = moveWidget(draft, widget.id, delta))}
				onsize={(size: WidgetSize) => update(widget.id, (w) => ({ ...w, size }))}
				onconfigure={() => configure(widget)}
				onremove={() => draft && (draft = draft.filter((w) => w.id !== widget.id))}
				ondragstart={() => (dragId = widget.id)}
				ondragend={() => (dragId = null)}
				ondrop={() => drop(widget.id)}
			>
				{#if widget.type === 'agentGrid'}
					<AgentGrid {agents} {runs} {loading} title={widget.title} />
				{:else if widget.type === 'inbox'}
					<InboxSummary count={status?.pendingInputCount ?? 0} title={widget.title} />
				{:else if widget.type === 'runningNow'}
					<RunningNow {agents} {runs} title={widget.title} />
				{:else if widget.type === 'upcomingJobs'}
					<UpcomingJobs jobs={status?.jobs.nextRuns ?? []} {agents} title={widget.title} />
				{:else if widget.type === 'usage'}
					<UsageWidget title={widget.title} range={o.range} />
				{:else if widget.type === 'pinnedArtifacts'}
					<PinnedArtifactsWidget title={widget.title} limit={o.limit} />
				{:else if widget.type === 'artifact' && o.artifactId}
					<ArtifactWidget title={widget.title} artifactId={o.artifactId} />
				{:else if widget.type === 'markdown'}
					<MarkdownWidget title={widget.title} content={o.content} />
				{:else if widget.type === 'quickPrompt' && o.agentId}
					<QuickPromptWidget
						title={widget.title}
						agentId={o.agentId}
						placeholder={o.placeholder}
						{agents}
					/>
				{:else if widget.type === 'jobStatus' && o.jobId}
					<JobStatusWidget title={widget.title} jobId={o.jobId} count={o.count} />
				{/if}
			</WidgetFrame>
		{/each}
	</div>
</div>

<WidgetPicker bind:open={pickerOpen} onpick={pick} />
<WidgetConfig bind:open={configOpen} widget={configuring} {agents} onsave={configured} />
