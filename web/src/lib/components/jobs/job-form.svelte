<script lang="ts">
	import { untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import { listOutputTypes, outputTypeQueryKeys } from '#lib/api/output-types.ts';
	import { listThreads } from '#lib/api/threads.ts';
	import {
		concurrencyPolicies,
		createJob,
		jobLimits,
		renderDraft,
		threadPolicies,
		updateJob,
		type JobConcurrencyPolicy,
		type JobRequest,
		type JobThreadPolicy,
		type JobWithEtag
	} from '#lib/api/jobs.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';

	// Job editor → settings (spec 16 §7): agent, name, prompt template with variable chips and a live preview, thread
	// policy, output type override, concurrency, retries, timeout.

	let {
		initial = null,
		agentId: defaultAgentId = '',
		onsaved
	}: {
		initial?: JobWithEtag | null;
		agentId?: string;
		onsaved: (result: JobWithEtag) => void | Promise<void>;
	} = $props();

	function draftOf(source: JobWithEtag | null): JobRequest {
		const job = source?.job;
		return {
			agentId: job?.agentId ?? defaultAgentId,
			name: job?.name ?? '',
			description: job?.description ?? '',
			promptTemplate: job?.promptTemplate ?? '',
			threadPolicy: job?.threadPolicy ?? 'NewThreadPerRun',
			fixedThreadId: job?.fixedThreadId ?? null,
			outputTypeId: job?.outputTypeId ?? null,
			concurrencyPolicy: job?.concurrencyPolicy ?? 'Skip',
			maxAttempts: job?.maxAttempts ?? 1,
			timeoutMinutes: job?.timeoutMinutes ?? 60,
			enabled: job?.enabled ?? true
		};
	}

	let draft = $state<JobRequest>(untrack(() => draftOf(initial)));
	let base = $state(untrack(() => JSON.stringify(draftOf(initial))));
	let saving = $state(false);
	let errors = $state<Record<string, string[]>>({});
	let template = $state<HTMLTextAreaElement | null>(null);

	const dirty = $derived(JSON.stringify(draft) !== base);

	const agents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));
	const outputTypes = createQuery(() => ({
		queryKey: outputTypeQueryKeys.all,
		queryFn: listOutputTypes
	}));
	const threads = createQuery(() => ({
		queryKey: ['threads', draft.agentId, { archived: false }] as const,
		queryFn: () => listThreads(draft.agentId),
		enabled: !!draft.agentId && draft.threadPolicy === 'FixedThread'
	}));

	$effect(() => {
		// The first agent, for a new job without one.
		if (!draft.agentId && agents.data?.length) draft.agentId = agents.data[0].id;
	});

	// Debounced live preview of the template.
	let previewed = $state(untrack(() => ({ template: draft.promptTemplate, name: draft.name })));
	$effect(() => {
		const next = { template: draft.promptTemplate, name: draft.name };
		const timer = setTimeout(() => (previewed = next), 300);
		return () => clearTimeout(timer);
	});
	const preview = createQuery(() => ({
		queryKey: ['jobs', 'render-draft', previewed.template, previewed.name] as const,
		queryFn: () => previewOf(previewed.template, previewed.name || 'Job'),
		enabled: previewed.template.length > 0,
		retry: false
	}));

	/** The rendered draft; run variables stay visible as `{{name}}` (they get their value in "Run now"). */
	async function previewOf(promptTemplate: string, jobName: string) {
		const first = await renderDraft({ promptTemplate, jobName });
		if (first.runVariables.length === 0) return first;
		const variables = Object.fromEntries(first.runVariables.map((name) => [name, `{{${name}}}`]));
		const shown = await renderDraft({ promptTemplate, jobName, variables });
		return {
			...shown,
			runVariables: first.runVariables,
			unknown: first.unknown.filter((name) => !first.runVariables.includes(name))
		};
	}

	const builtIns = [
		'date',
		'now',
		'weekday',
		'job.name',
		'trigger.kind',
		'trigger.missed',
		'lastRun.at',
		'lastRun.status',
		'payload'
	];

	function insert(name: string) {
		const text = `{{${name}}}`;
		const el = template;
		const value = draft.promptTemplate;
		const start = el?.selectionStart ?? value.length;
		const end = el?.selectionEnd ?? value.length;
		draft.promptTemplate = value.slice(0, start) + text + value.slice(end);
		requestAnimationFrame(() => {
			el?.focus();
			el?.setSelectionRange(start + text.length, start + text.length);
		});
	}

	function fieldErrors(name: string): string[] {
		const key = Object.keys(errors).find((k) => k.toLowerCase() === name.toLowerCase());
		return key ? errors[key] : [];
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		saving = true;
		errors = {};
		const body: JobRequest = {
			...draft,
			description: draft.description?.trim() || null,
			fixedThreadId: draft.threadPolicy === 'FixedThread' ? draft.fixedThreadId : null
		};
		try {
			const result = initial
				? await updateJob(initial.job.id, initial.etag, body)
				: await createJob(body);
			base = JSON.stringify(draftOf(result));
			draft = draftOf(result);
			toast.success(t('jobs.editor.saved'));
			await onsaved(result);
		} catch (error) {
			if (error instanceof ApiError) {
				errors = error.field ? { [error.field]: [error.message] } : error.errors;
				toast.error(error.status === 412 ? t('jobs.editor.conflict') : error.message);
			} else {
				toast.error(String(error));
			}
		} finally {
			saving = false;
		}
	}

	const selectClass = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
</script>

<Card class="p-4">
	<form class="flex flex-col gap-4" onsubmit={save} data-testid="job-form">
		<div class="grid gap-4 sm:grid-cols-2">
			<div class="flex flex-col gap-1.5">
				<Label for="job-agent">{t('jobs.field.agent')}</Label>
				<select id="job-agent" class={selectClass} bind:value={draft.agentId} required>
					{#each agents.data ?? [] as agent (agent.id)}
						<option value={agent.id}>{agent.name}</option>
					{/each}
				</select>
			</div>
			<FormField
				id="job-name"
				label={t('jobs.field.name')}
				bind:value={draft.name}
				required
				maxlength={100}
				errors={fieldErrors('name')}
			/>
		</div>
		<FormField
			id="job-description"
			label={t('jobs.field.description')}
			bind:value={draft.description}
			maxlength={500}
		/>

		<div class="flex flex-col gap-1.5">
			<Label for="job-template">{t('jobs.field.template')}</Label>
			<textarea
				id="job-template"
				bind:this={template}
				bind:value={draft.promptTemplate}
				required
				rows="6"
				class="rounded-md border border-input bg-surface px-3 py-2 font-mono text-sm shadow-xs"
				placeholder={t('jobs.field.templatePlaceholder')}
				aria-invalid={fieldErrors('promptTemplate').length > 0 || undefined}></textarea>
			{#if fieldErrors('promptTemplate').length}
				<p class="text-xs text-destructive">{fieldErrors('promptTemplate').join(' ')}</p>
			{/if}
			<div class="flex flex-wrap gap-1" aria-label={t('jobs.field.variables')}>
				{#each builtIns as name (name)}
					<button
						type="button"
						class="rounded-full border px-2 py-0.5 font-mono text-xs hover:bg-muted"
						onclick={() => insert(name)}
					>
						{name}
					</button>
				{/each}
			</div>
			<p class="text-xs text-muted-foreground">{t('jobs.field.templateHelp')}</p>
		</div>

		{#if draft.promptTemplate}
			<div class="flex flex-col gap-1.5 rounded-md bg-muted/50 p-3" data-testid="template-preview">
				<p class="text-xs font-medium text-muted-foreground">{t('jobs.field.preview')}</p>
				{#if preview.isError}
					<p role="alert" class="text-sm text-destructive">{preview.error?.message}</p>
				{:else if preview.data}
					<pre class="text-sm whitespace-pre-wrap">{preview.data.text}</pre>
					{#if preview.data.runVariables.length}
						<p class="text-xs text-muted-foreground">
							{t('jobs.field.runVariables', { names: preview.data.runVariables.join(', ') })}
						</p>
					{/if}
					{#if preview.data.unknown.length}
						<p class="text-xs text-status-waiting">
							{t('jobs.field.unknown', { names: preview.data.unknown.join(', ') })}
						</p>
					{/if}
				{/if}
			</div>
		{/if}

		<div class="grid gap-4 sm:grid-cols-2">
			<div class="flex flex-col gap-1.5">
				<Label for="job-thread-policy">{t('jobs.field.threadPolicy')}</Label>
				<select
					id="job-thread-policy"
					class={selectClass}
					value={draft.threadPolicy}
					onchange={(e) => (draft.threadPolicy = e.currentTarget.value as JobThreadPolicy)}
				>
					{#each threadPolicies as policy (policy)}
						<option value={policy}>{t(`jobs.threadPolicy.${policy}` as MessageKey)}</option>
					{/each}
				</select>
			</div>
			{#if draft.threadPolicy === 'FixedThread'}
				<div class="flex flex-col gap-1.5">
					<Label for="job-fixed-thread">{t('jobs.field.fixedThread')}</Label>
					<select
						id="job-fixed-thread"
						class={selectClass}
						value={draft.fixedThreadId ?? ''}
						onchange={(e) => (draft.fixedThreadId = e.currentTarget.value || null)}
					>
						<option value="">{t('jobs.field.fixedThreadPick')}</option>
						{#each threads.data ?? [] as thread (thread.id)}
							<option value={thread.id}>{thread.title || t('jobs.field.untitled')}</option>
						{/each}
					</select>
					{#if fieldErrors('fixedThreadId').length}
						<p class="text-xs text-destructive">{fieldErrors('fixedThreadId').join(' ')}</p>
					{/if}
				</div>
			{/if}
			<div class="flex flex-col gap-1.5">
				<Label for="job-output-type">{t('jobs.field.outputType')}</Label>
				<select
					id="job-output-type"
					class={selectClass}
					value={draft.outputTypeId ?? ''}
					onchange={(e) => (draft.outputTypeId = e.currentTarget.value || null)}
				>
					<option value="">{t('jobs.field.outputTypeAgent')}</option>
					{#each outputTypes.data ?? [] as type (type.id)}
						<option value={type.id}>{type.name}</option>
					{/each}
				</select>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="job-concurrency">{t('jobs.field.concurrency')}</Label>
				<select
					id="job-concurrency"
					class={selectClass}
					value={draft.concurrencyPolicy}
					onchange={(e) =>
						(draft.concurrencyPolicy = e.currentTarget.value as JobConcurrencyPolicy)}
				>
					{#each concurrencyPolicies as policy (policy)}
						<option value={policy}>{t(`jobs.concurrency.${policy}` as MessageKey)}</option>
					{/each}
				</select>
			</div>
			<FormField
				id="job-attempts"
				type="number"
				label={t('jobs.field.maxAttempts')}
				hint={t('jobs.field.maxAttemptsHint')}
				min={1}
				max={jobLimits.maxAttempts}
				bind:value={draft.maxAttempts}
				errors={fieldErrors('maxAttempts')}
			/>
			<FormField
				id="job-timeout"
				type="number"
				label={t('jobs.field.timeout')}
				min={1}
				max={jobLimits.maxTimeoutMinutes}
				bind:value={draft.timeoutMinutes}
				errors={fieldErrors('timeoutMinutes')}
			/>
		</div>

		<div class="flex justify-end gap-2">
			{#if initial && dirty}
				<Button type="button" variant="ghost" onclick={() => (draft = draftOf(initial))}>
					{t('jobs.editor.discard')}
				</Button>
			{/if}
			<Button type="submit" disabled={saving || (!!initial && !dirty)} data-testid="job-save">
				{initial ? t('jobs.editor.save') : t('jobs.editor.create')}
			</Button>
		</div>
	</form>
</Card>
