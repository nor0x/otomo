<script lang="ts">
	import { untrack } from 'svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { artifactQueryKeys, listArtifacts } from '#lib/api/artifacts.ts';
	import { jobQueryKeys, listJobs } from '#lib/api/jobs.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import {
		layoutLimits,
		widgetCatalog,
		type UsageRange,
		type Widget,
		type WidgetType
	} from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// Configures one widget (spec 20 §6.2): its title and the options its type takes (layout.schema.json). Used for a
	// new widget before it goes on the dashboard, and for "Configure" in edit mode.

	let {
		open = $bindable(false),
		widget,
		agents,
		onsave
	}: {
		open?: boolean;
		widget: (Widget & { type: WidgetType }) | null;
		agents: { id: string; name: string }[];
		onsave: (widget: Widget) => void;
	} = $props();

	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
	const ranges: UsageRange[] = ['24h', '7d', '30d'];

	let title = $state('');
	let range = $state<UsageRange>('7d');
	let limit = $state<number | null>(6);
	let artifactId = $state('');
	let content = $state('');
	let agentId = $state('');
	let placeholder = $state('');
	let jobId = $state('');
	let count = $state<number | null>(5);

	// A new widget (or another one) resets the form; nothing else does (the agent list may change while it is open).
	$effect(() => {
		const w = widget;
		untrack(() => reset(w));
	});

	function reset(w: Widget | null) {
		const o = w?.options ?? {};
		title = w?.title ?? '';
		range = o.range ?? '7d';
		limit = o.limit ?? 6;
		artifactId = o.artifactId ?? '';
		content = o.content ?? '';
		agentId = o.agentId ?? agents[0]?.id ?? '';
		placeholder = o.placeholder ?? '';
		jobId = o.jobId ?? '';
		count = o.count ?? 5;
	}

	const type = $derived(widget?.type);
	const artifacts = createQuery(() => ({
		queryKey: [...artifactQueryKeys.list({ archived: false }), 'picker'],
		queryFn: () => listArtifacts({ archived: false }, undefined, 100),
		enabled: open && type === 'artifact'
	}));
	const jobs = createQuery(() => ({
		queryKey: jobQueryKeys.list(false),
		queryFn: () => listJobs(),
		enabled: open && type === 'jobStatus'
	}));

	const inRange = (n: number | null, r: { min: number; max: number }) =>
		n !== null && Number.isInteger(n) && n >= r.min && n <= r.max;

	const valid = $derived.by(() => {
		switch (type) {
			case 'pinnedArtifacts':
				return inRange(limit, layoutLimits.pinnedArtifacts);
			case 'artifact':
				return !!artifactId;
			case 'markdown':
				return !!content.trim() && content.length <= layoutLimits.markdown;
			case 'quickPrompt':
				return !!agentId;
			case 'jobStatus':
				return !!jobId && inRange(count, layoutLimits.jobRuns);
			default:
				return true;
		}
	});

	function options(): Widget['options'] {
		switch (type) {
			case 'usage':
				return { range };
			case 'pinnedArtifacts':
				return { limit: limit ?? 6 };
			case 'artifact':
				return { artifactId };
			case 'markdown':
				return { content };
			case 'quickPrompt':
				return placeholder.trim() ? { agentId, placeholder: placeholder.trim() } : { agentId };
			case 'jobStatus':
				return { jobId, count: count ?? 5 };
			default:
				return undefined;
		}
	}

	function save(event: SubmitEvent) {
		event.preventDefault();
		if (!widget || !valid) return;
		const next: Widget = { id: widget.id, type: widget.type, size: widget.size };
		if (title.trim()) next.title = title.trim();
		const o = options();
		if (o) next.options = o;
		onsave(next);
		open = false;
	}
</script>

<Dialog
	bind:open
	title={widget ? t('layout.configureTitle', { type: t(`layout.widget.${widget.type}`) }) : ''}
	class="max-h-[80vh] overflow-y-auto p-5"
>
	{#if widget}
		<h2 class="mb-4 text-base font-semibold">
			{t('layout.configureTitle', { type: t(`layout.widget.${widget.type}`) })}
		</h2>
		<form class="flex flex-col gap-4" onsubmit={save} data-testid="widget-config">
			<div class="flex flex-col gap-1.5">
				<Label for="widget-title">{t('layout.option.title')}</Label>
				<Input id="widget-title" maxlength={layoutLimits.title} bind:value={title} />
			</div>

			{#if type === 'usage'}
				<div class="flex flex-col gap-1.5">
					<Label for="widget-range">{t('layout.option.range')}</Label>
					<select id="widget-range" class={select} bind:value={range}>
						{#each ranges as r (r)}
							<option value={r}>{t(`layout.usage.range.${r}`)}</option>
						{/each}
					</select>
				</div>
			{:else if type === 'pinnedArtifacts'}
				<div class="flex flex-col gap-1.5">
					<Label for="widget-limit">{t('layout.option.limit')}</Label>
					<Input
						id="widget-limit"
						type="number"
						min={layoutLimits.pinnedArtifacts.min}
						max={layoutLimits.pinnedArtifacts.max}
						bind:value={limit}
					/>
				</div>
			{:else if type === 'artifact'}
				<div class="flex flex-col gap-1.5">
					<Label for="widget-artifact">{t('layout.option.artifact')}</Label>
					<select
						id="widget-artifact"
						class={select}
						bind:value={artifactId}
						data-testid="widget-artifact"
					>
						<option value="" disabled>{t('layout.option.choose')}</option>
						{#each artifacts.data?.items ?? [] as artifact (artifact.id)}
							<option value={artifact.id}>{artifact.title}</option>
						{/each}
					</select>
					{#if artifacts.data && artifacts.data.items.length === 0}
						<p class="text-xs text-muted-foreground">{t('layout.option.noArtifacts')}</p>
					{/if}
				</div>
			{:else if type === 'markdown'}
				<div class="flex flex-col gap-1.5">
					<Label for="widget-content">{t('layout.option.content')}</Label>
					<textarea
						id="widget-content"
						rows="8"
						maxlength={layoutLimits.markdown}
						class="rounded-md border border-input bg-surface px-3 py-2 font-mono text-sm shadow-xs"
						bind:value={content}
						data-testid="widget-content"></textarea>
				</div>
			{:else if type === 'quickPrompt'}
				<div class="flex flex-col gap-1.5">
					<Label for="widget-agent">{t('layout.option.agent')}</Label>
					<select id="widget-agent" class={select} bind:value={agentId} data-testid="widget-agent">
						<option value="" disabled>{t('layout.option.choose')}</option>
						{#each agents as agent (agent.id)}
							<option value={agent.id}>{agent.name}</option>
						{/each}
					</select>
				</div>
				<div class="flex flex-col gap-1.5">
					<Label for="widget-placeholder">{t('layout.option.placeholder')}</Label>
					<Input
						id="widget-placeholder"
						maxlength={layoutLimits.placeholder}
						bind:value={placeholder}
					/>
				</div>
			{:else if type === 'jobStatus'}
				<div class="flex flex-col gap-1.5">
					<Label for="widget-job">{t('layout.option.job')}</Label>
					<select id="widget-job" class={select} bind:value={jobId} data-testid="widget-job">
						<option value="" disabled>{t('layout.option.choose')}</option>
						{#each jobs.data ?? [] as job (job.id)}
							<option value={job.id}>{job.name}</option>
						{/each}
					</select>
				</div>
				<div class="flex flex-col gap-1.5">
					<Label for="widget-count">{t('layout.option.count')}</Label>
					<Input
						id="widget-count"
						type="number"
						min={layoutLimits.jobRuns.min}
						max={layoutLimits.jobRuns.max}
						bind:value={count}
					/>
				</div>
			{/if}

			{#if widgetCatalog[widget.type].required.length && !valid}
				<p class="text-xs text-muted-foreground">{t('layout.option.required')}</p>
			{/if}
			<div class="flex justify-end gap-2">
				<Button variant="outline" onclick={() => (open = false)}>{t('common.cancel')}</Button>
				<Button type="submit" disabled={!valid} data-testid="widget-config-save">
					{t('layout.option.save')}
				</Button>
			</div>
		</form>
	{/if}
</Dialog>
