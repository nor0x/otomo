<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import {
		Check,
		ChevronRight,
		CircleSlash,
		Clock,
		KeyRound,
		MessageCircleQuestion,
		ShieldAlert,
		ShieldCheck,
		X
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		answerInputRequest,
		cancelInputRequest,
		cleanForm,
		editDiff,
		formDefaults,
		missingRequired,
		summarizeResponse,
		type ApprovalPayload,
		type ApprovalRemember,
		type InputRequest,
		type QuestionPayload,
		type QuestionResponse,
		type SecretPayload
	} from '#lib/api/inputs.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import ApprovalPreview from './approval-preview.svelte';
	import QuestionUi from './question-ui.svelte';
	import SchemaForm from './schema-form.svelte';
	import SecretRequestCard from './secret-request-card.svelte';

	/**
	 * An approval or question card (spec 15 §7), in the chat and the inbox. Pending cards are answerable; answered,
	 * expired and dismissed cards collapse to a one-line summary.
	 */
	let {
		id,
		payload,
		resolution = null,
		agentName = null,
		agentId = null,
		threadId = null,
		compact = false,
		onresolved
	}: {
		id: string;
		payload: QuestionPayload | ApprovalPayload | SecretPayload;
		/** Null while pending. */
		resolution?: { response: unknown; answeredBy: 'User' | 'Timeout' | 'Cancelled' } | null;
		/** Shown in the inbox, where cards of several agents are listed. */
		agentName?: string | null;
		/** The request's agent and thread: a question UI's `@Compose` opens that thread's composer from the inbox. */
		agentId?: string | null;
		threadId?: string | null;
		/** The inbox list: a question's UI opens on demand (spec 27 §6.6). */
		compact?: boolean;
		onresolved?: (request: InputRequest) => void;
	} = $props();

	let busy = $state(false);
	let expanded = $state(false);
	let rejecting = $state(false);
	let note = $state('');
	let selected = $state<string[]>([]);
	let text = $state('');
	let form = $state<Record<string, unknown>>({});
	let missing = $state<string[]>([]);
	let submittedLocally = $state(false);

	const question = $derived(payload.kind === 'Question' ? payload : null);
	const approval = $derived(payload.kind === 'Approval' ? payload : null);
	const secret = $derived(payload.kind === 'Secret' ? payload : null);
	const pending = $derived(!resolution && !submittedLocally);
	const options = $derived(question?.options ?? []);
	const ui = $derived(question?.ui ?? null);
	let uiOpen = $state(false);
	// A question with a UI takes free text only when the agent asked for it (spec 27 §5.5).
	const freeText = $derived(
		!!question && (question.allowFreeText || (!options.length && !question.schema && !ui))
	);
	// A single choice without other inputs is answered by clicking the option.
	const oneClick = $derived(
		!!question && !question.multiSelect && !freeText && !question.schema && options.length > 0
	);

	// Fill the form's defaults once. (A schema without defaults yields `{}`; checking for an empty form instead
	// would assign a new object on every run and loop.)
	let formFilled = false;
	$effect.pre(() => {
		const schema = question?.schema;
		if (!schema || formFilled) return;
		formFilled = true;
		form = formDefaults(schema);
	});

	const summary = $derived(
		resolution && payload.kind !== 'Secret'
			? summarizeResponse(payload, resolution.response, resolution.answeredBy)
			: null
	);

	async function run(action: () => Promise<InputRequest>) {
		busy = true;
		try {
			const request = await action();
			submittedLocally = true;
			onresolved?.(request);
		} catch (error) {
			if (error instanceof ApiError && error.errorCode === 'not_pending') {
				submittedLocally = true;
				toast.info(t('input.error.notPending'));
			} else {
				toast.error(
					error instanceof ApiError ? (error.detail ?? error.title) : t('input.error.failed')
				);
			}
		} finally {
			busy = false;
		}
	}

	/** A question UI's `@ToAssistant`: resolves to whether the answer was accepted. */
	async function answerFromUi(response: QuestionResponse): Promise<boolean> {
		await run(() => answerInputRequest(id, response));
		return submittedLocally;
	}

	function approve(remember: ApprovalRemember) {
		void run(() => answerInputRequest(id, { decision: 'approve', remember }));
	}

	function reject() {
		const trimmed = note.trim();
		void run(() =>
			answerInputRequest(id, { decision: 'reject', ...(trimmed ? { note: trimmed } : {}) })
		);
	}

	function submitQuestion(optionId?: string) {
		if (!question) return;
		const response: QuestionResponse = {};
		const ids = optionId ? [optionId] : selected;
		if (ids.length) response.selectedOptionIds = ids;
		if (text.trim()) response.text = text.trim();
		if (question.schema) {
			missing = missingRequired(question.schema, form);
			if (missing.length) return;
			response.formValues = cleanForm(form);
		}
		if (!response.selectedOptionIds && !response.text && !response.formValues) {
			toast.error(t('input.error.empty'));
			return;
		}
		void run(() => answerInputRequest(id, response));
	}

	function toggle(optionId: string) {
		if (question?.multiSelect) {
			selected = selected.includes(optionId)
				? selected.filter((s) => s !== optionId)
				: [...selected, optionId];
		} else {
			selected = selected[0] === optionId ? [] : [optionId];
		}
	}

	function dismiss() {
		void run(() => cancelInputRequest(id));
	}

	function argumentsOf(a: ApprovalPayload): Record<string, unknown> {
		return a.arguments && typeof a.arguments === 'object'
			? (a.arguments as Record<string, unknown>)
			: {};
	}

	const riskClass: Record<string, string> = {
		ReadOnly: 'bg-muted text-muted-foreground',
		Write: 'bg-status-waiting/15 text-status-waiting',
		External: 'bg-status-waiting/15 text-status-waiting',
		Destructive: 'bg-destructive/15 text-destructive'
	};
</script>

<div
	class={cn(
		'rounded-lg border text-sm',
		pending ? 'border-primary/40 bg-surface shadow-sm' : 'bg-surface'
	)}
	data-testid="input-card"
	data-kind={payload.kind}
	data-status={pending ? 'pending' : 'resolved'}
	data-request-id={id}
>
	{#if secret}
		<SecretRequestCard
			{id}
			payload={secret}
			{resolution}
			{agentName}
			{agentId}
			{threadId}
			{onresolved}
		/>
	{:else if !pending && summary}
		<button
			type="button"
			class="flex w-full items-center gap-2 px-3 py-2 text-left"
			aria-expanded={expanded}
			onclick={() => (expanded = !expanded)}
		>
			{#if resolution?.answeredBy === 'Cancelled'}
				<CircleSlash class="size-4 shrink-0 text-muted-foreground" />
			{:else if resolution?.answeredBy === 'Timeout'}
				<Clock class="size-4 shrink-0 text-muted-foreground" />
			{:else if approval && (resolution?.response as { decision?: string })?.decision !== 'approve'}
				<X class="size-4 shrink-0 text-destructive" />
			{:else}
				<Check class="size-4 shrink-0 text-status-running" />
			{/if}
			<span class="min-w-0 truncate font-medium">
				{approval ? approval.toolName : t('input.question.title')}
			</span>
			<span class="min-w-0 flex-1 truncate text-muted-foreground" data-testid="input-summary">
				{t(summary.key, summary.values)}
			</span>
			<ChevronRight
				class={cn(
					'size-4 shrink-0 text-muted-foreground transition-transform',
					expanded && 'rotate-90'
				)}
			/>
		</button>
		{#if expanded}
			<div class="border-t px-3 py-2">
				{#if approval}
					<pre
						{@attach scrollable}
						class="max-h-64 overflow-auto rounded-md bg-muted p-2 text-xs">{JSON.stringify(
							approval.arguments,
							null,
							2
						)}</pre>
				{:else if question}
					<Markdown source={question.prompt} class="text-sm" />
				{/if}
			</div>
		{/if}
	{:else if !pending}
		<p class="px-3 py-2 text-muted-foreground" data-testid="input-summary">
			{t('input.summary.sent')}
		</p>
	{:else if approval}
		{@const args = argumentsOf(approval)}
		{@const diff = approval.toolName === 'edit_file' ? editDiff(approval.arguments) : null}
		<div class="flex flex-col gap-3 p-3">
			<div class="flex items-start gap-2">
				<ShieldAlert class="mt-0.5 size-4 shrink-0 text-status-waiting" />
				<div class="min-w-0 flex-1">
					<p class="font-medium">
						{agentName
							? t('input.approval.titleWithAgent', { agent: agentName, tool: approval.toolName })
							: t('input.approval.title', { tool: approval.toolName })}
					</p>
					{#if approval.summary}
						<p class="text-sm" data-testid="approval-summary">{approval.summary}</p>
					{/if}
					<p class="text-xs text-muted-foreground">{approval.reason}</p>
				</div>
				<span
					class={cn('rounded-full px-2 py-0.5 text-xs font-medium', riskClass[approval.risk])}
					data-testid="risk"
				>
					{t(`input.risk.${approval.risk}`)}
				</span>
			</div>
			{#if approval.preview}
				<ApprovalPreview preview={approval.preview} />
				<details class="text-xs">
					<summary class="cursor-pointer text-muted-foreground">
						{t('approval.preview.patch')}
					</summary>
					<pre
						{@attach scrollable}
						class="mt-1 max-h-64 overflow-auto rounded-md bg-muted p-2"
						data-testid="approval-arguments">{JSON.stringify(approval.arguments, null, 2)}</pre>
				</details>
			{:else if approval.toolName === 'shell' && typeof args.command === 'string'}
				<pre
					{@attach scrollable}
					class="max-h-64 overflow-auto rounded-md bg-muted p-2 font-mono text-xs"
					data-testid="approval-command"><span class="text-muted-foreground select-none"
						>$ </span>{args.command}</pre>
				{#if approval.sessionSecrets?.length}
					<div class="flex flex-wrap gap-1" data-testid="approval-session-secrets">
						{#each approval.sessionSecrets as name (name)}
							<span
								class="inline-flex items-center gap-1 rounded-full border px-2 py-0.5 text-xs text-muted-foreground"
							>
								<KeyRound class="size-3" />{t('input.approval.usesSessionSecret', { name })}
							</span>
						{/each}
					</div>
				{/if}
				{#if approval.agentSecrets?.length}
					<div class="flex flex-wrap gap-1" data-testid="approval-agent-secrets">
						{#each approval.agentSecrets as name (name)}
							<span
								class="inline-flex items-center gap-1 rounded-full border px-2 py-0.5 text-xs text-muted-foreground"
							>
								<KeyRound class="size-3" />{t('input.approval.usesAgentSecret', { name })}
							</span>
						{/each}
					</div>
				{/if}
			{:else if diff}
				<div
					class="overflow-hidden rounded-md border font-mono text-xs"
					data-testid="approval-diff"
				>
					{#if typeof args.path === 'string'}<p class="border-b bg-muted px-2 py-1">
							{args.path}
						</p>{/if}
					<pre
						{@attach scrollable}
						class="max-h-64 overflow-auto p-2">{#each diff.removed as line, i (i)}<span
								class="block bg-destructive/10 text-destructive">- {line}</span
							>{/each}{#each diff.added as line, i (i)}<span
								class="block bg-status-running/10 text-status-running">+ {line}</span
							>{/each}</pre>
				</div>
			{:else}
				<pre
					{@attach scrollable}
					class="max-h-64 overflow-auto rounded-md bg-muted p-2 text-xs"
					data-testid="approval-arguments">{JSON.stringify(approval.arguments, null, 2)}</pre>
			{/if}
			{#if rejecting}
				<div class="flex flex-col gap-2">
					<label class="text-xs font-medium" for={`${id}-note`}>{t('input.approval.note')}</label>
					<textarea
						id={`${id}-note`}
						bind:value={note}
						rows="2"
						maxlength="2000"
						class="w-full rounded-md border border-input bg-surface p-2 text-sm shadow-xs"
					></textarea>
					<div class="flex flex-wrap gap-2">
						<Button
							variant="destructive"
							size="sm"
							disabled={busy}
							onclick={reject}
							data-testid="reject-confirm"
						>
							<X />{t('input.approval.reject')}
						</Button>
						<Button variant="ghost" size="sm" disabled={busy} onclick={() => (rejecting = false)}>
							{t('common.cancel')}
						</Button>
					</div>
				</div>
			{:else}
				<div class="flex flex-wrap gap-2">
					<Button size="sm" disabled={busy} onclick={() => approve('once')} data-testid="approve">
						<ShieldCheck />{t('input.approval.approve')}
					</Button>
					{#if approval.rememberPatterns.length}
						<Button
							variant="outline"
							size="sm"
							disabled={busy}
							title={approval.rememberPatterns.join('\n')}
							onclick={() => approve('thread')}
							data-testid="approve-thread"
						>
							{t('input.approval.approveThread')}
						</Button>
						<Button
							variant="outline"
							size="sm"
							disabled={busy}
							title={approval.rememberPatterns.join('\n')}
							onclick={() => approve('always')}
							data-testid="approve-always"
						>
							{t('input.approval.approveAlways')}
						</Button>
					{/if}
					<Button
						variant="ghost"
						size="sm"
						disabled={busy}
						onclick={() => (rejecting = true)}
						data-testid="reject"
					>
						<X />{t('input.approval.reject')}
					</Button>
				</div>
				{#if approval.rememberPatterns.length}
					<p class="text-xs text-muted-foreground">
						{t('input.approval.patterns', { patterns: approval.rememberPatterns.join(', ') })}
					</p>
				{/if}
			{/if}
		</div>
	{:else if question}
		<div class="flex flex-col gap-3 p-3">
			<div class="flex items-start gap-2">
				<MessageCircleQuestion class="mt-0.5 size-4 shrink-0 text-primary" />
				<div class="min-w-0 flex-1">
					<Markdown source={question.prompt} class="text-sm" />
				</div>
			</div>
			{#if options.length}
				<div class="flex flex-col gap-2" role={question.multiSelect ? 'group' : 'radiogroup'}>
					{#each options as option (option.id)}
						{@const chosen = selected.includes(option.id)}
						<button
							type="button"
							role={question.multiSelect ? 'checkbox' : 'radio'}
							aria-checked={chosen}
							disabled={busy}
							class={cn(
								'flex items-start gap-2 rounded-md border px-3 py-2 text-left transition-colors hover:bg-muted',
								chosen && 'border-primary bg-primary/5'
							)}
							onclick={() => (oneClick ? submitQuestion(option.id) : toggle(option.id))}
							data-testid={`option-${option.id}`}
						>
							{#if !oneClick}
								<span
									class={cn(
										'mt-0.5 flex size-4 shrink-0 items-center justify-center border',
										question.multiSelect ? 'rounded' : 'rounded-full',
										chosen && 'border-primary bg-primary text-primary-foreground'
									)}
								>
									{#if chosen}<Check class="size-3" />{/if}
								</span>
							{/if}
							<span class="min-w-0">
								<span class="block font-medium">{option.label}</span>
								{#if option.description}
									<span class="block text-xs text-muted-foreground">{option.description}</span>
								{/if}
							</span>
						</button>
					{/each}
				</div>
			{/if}
			{#if ui}
				{#if compact && !uiOpen}
					<Button
						variant="outline"
						size="sm"
						class="self-start"
						onclick={() => (uiOpen = true)}
						data-testid="show-question-ui"
					>
						{t('input.question.showUi')}
					</Button>
				{:else}
					<QuestionUi
						requestId={id}
						program={ui.program}
						disabled={busy}
						{agentId}
						{threadId}
						onanswer={answerFromUi}
					/>
				{/if}
			{/if}
			{#if question.schema}
				<SchemaForm schema={question.schema} values={form} idPrefix={`q-${id}`} {missing} />
			{/if}
			{#if freeText}
				<textarea
					bind:value={text}
					rows="2"
					maxlength="20000"
					placeholder={options.length
						? t('input.question.otherAnswer')
						: t('input.question.answer')}
					aria-label={t('input.question.answer')}
					class="w-full rounded-md border border-input bg-surface p-2 text-sm shadow-xs"
					data-testid="free-text"></textarea>
			{/if}
			<div class="flex flex-wrap gap-2">
				{#if !oneClick && (!ui || freeText)}
					<Button
						size="sm"
						disabled={busy}
						onclick={() => submitQuestion()}
						data-testid="submit-answer"
					>
						<Check />{t('input.question.submit')}
					</Button>
				{/if}
				<Button variant="ghost" size="sm" disabled={busy} onclick={dismiss} data-testid="dismiss">
					{t('input.question.dismiss')}
				</Button>
				{#if question.timeoutMinutes}
					<span class="ml-auto self-center text-xs text-muted-foreground">
						{t('input.question.timeout', { minutes: question.timeoutMinutes })}
					</span>
				{/if}
			</div>
		</div>
	{/if}
</div>
