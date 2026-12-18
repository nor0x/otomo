<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import {
		CalendarClock,
		Copy,
		Hand,
		Pencil,
		Plus,
		RefreshCw,
		Trash2,
		Webhook
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import {
		addTrigger,
		curlExample,
		deleteTrigger,
		rotateWebhookToken,
		updateTrigger,
		type Job,
		type JobTrigger
	} from '#lib/api/jobs.ts';
	import { t } from '#lib/i18n/t.ts';
	import CronBuilder from './cron-builder.svelte';
	import { describeTrigger, formatWhen } from './describe.ts';

	// Job editor → triggers (spec 16 §7): schedules, webhooks (URL shown once), manual.

	let { job, onchanged }: { job: Job; onchanged: () => Promise<void> | void } = $props();

	/** The schedule being added (`new`) or edited (a trigger id). */
	let editing = $state<string | null>(null);
	let expression = $state('0 8 * * *');
	let timeZone = $state<string | null>(null);
	let busy = $state(false);
	/** The webhook URL with its token, from the answer that created or rotated it: shown once. */
	let revealed = $state<{ triggerId: string; url: string } | null>(null);
	let rotating = $state<JobTrigger | null>(null);
	let rotateOpen = $state(false);
	let removing = $state<JobTrigger | null>(null);
	let removeOpen = $state(false);

	const hasManual = $derived(job.triggers.some((tr) => tr.kind === 'Manual'));

	async function act(action: () => Promise<unknown>, done?: string) {
		busy = true;
		try {
			await action();
			if (done) toast.success(done);
			await onchanged();
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			busy = false;
		}
	}

	function startSchedule(trigger?: JobTrigger) {
		expression = trigger?.cronExpression ?? '0 8 * * *';
		timeZone = trigger?.timeZone ?? null;
		editing = trigger?.id ?? 'new';
	}

	function saveSchedule() {
		const id = editing;
		void act(async () => {
			if (id === 'new') {
				await addTrigger(job.id, { kind: 'Cron', cronExpression: expression, timeZone });
			} else if (id) {
				const trigger = job.triggers.find((tr) => tr.id === id);
				await updateTrigger(job.id, id, {
					kind: 'Cron',
					cronExpression: expression,
					timeZone,
					enabled: trigger?.enabled ?? true
				});
			}
			editing = null;
		}, t('jobs.trigger.saved'));
	}

	function addWebhook() {
		void act(async () => {
			const trigger = await addTrigger(job.id, { kind: 'Webhook' });
			if (trigger.webhookUrl) revealed = { triggerId: trigger.id, url: trigger.webhookUrl };
		});
	}

	function rotate() {
		const trigger = rotating;
		rotateOpen = false;
		if (!trigger) return;
		void act(async () => {
			const updated = await rotateWebhookToken(job.id, trigger.id);
			if (updated.webhookUrl) revealed = { triggerId: updated.id, url: updated.webhookUrl };
		}, t('jobs.webhook.rotated'));
	}

	function remove() {
		const trigger = removing;
		removeOpen = false;
		if (!trigger) return;
		void act(async () => {
			await deleteTrigger(job.id, trigger.id);
			if (revealed?.triggerId === trigger.id) revealed = null;
		}, t('jobs.trigger.deleted'));
	}

	function toggle(trigger: JobTrigger, enabled: boolean) {
		void act(() =>
			updateTrigger(job.id, trigger.id, {
				kind: trigger.kind,
				cronExpression: trigger.cronExpression,
				timeZone: trigger.timeZone,
				enabled
			})
		);
	}

	async function copy(text: string) {
		try {
			await navigator.clipboard.writeText(text);
			toast.success(t('jobs.webhook.copied'));
		} catch {
			toast.error(t('jobs.webhook.copyFailed'));
		}
	}
</script>

<Card class="flex flex-col gap-3 p-4" data-testid="job-triggers">
	<div class="flex flex-wrap items-center justify-between gap-2">
		<h2 class="font-medium">{t('jobs.trigger.title')}</h2>
		<div class="flex flex-wrap gap-2">
			<Button size="sm" variant="outline" disabled={busy} onclick={() => startSchedule()}>
				<Plus />{t('jobs.trigger.addSchedule')}
			</Button>
			<Button size="sm" variant="outline" disabled={busy} onclick={addWebhook}>
				<Plus />{t('jobs.trigger.addWebhook')}
			</Button>
			{#if !hasManual}
				<Button
					size="sm"
					variant="outline"
					disabled={busy}
					onclick={() => act(() => addTrigger(job.id, { kind: 'Manual' }))}
				>
					<Plus />{t('jobs.trigger.addManual')}
				</Button>
			{/if}
		</div>
	</div>

	{#if editing === 'new'}
		<div class="flex flex-col gap-3 rounded-md border p-3">
			<CronBuilder id="new-schedule" bind:expression bind:timeZone />
			<div class="flex justify-end gap-2">
				<Button size="sm" variant="ghost" onclick={() => (editing = null)}>
					{t('common.cancel')}
				</Button>
				<Button size="sm" disabled={busy || !expression} onclick={saveSchedule}>
					{t('jobs.trigger.saveSchedule')}
				</Button>
			</div>
		</div>
	{/if}

	{#if job.triggers.length === 0 && editing !== 'new'}
		<p class="text-sm text-muted-foreground">{t('jobs.trigger.empty')}</p>
	{/if}

	<ul class="flex flex-col divide-y">
		{#each job.triggers as trigger (trigger.id)}
			<li class="flex flex-col gap-2 py-3" data-testid="job-trigger" data-kind={trigger.kind}>
				<div class="flex flex-wrap items-center gap-3">
					{#if trigger.kind === 'Cron'}
						<CalendarClock class="size-4 shrink-0 text-muted-foreground" />
					{:else if trigger.kind === 'Webhook'}
						<Webhook class="size-4 shrink-0 text-muted-foreground" />
					{:else}
						<Hand class="size-4 shrink-0 text-muted-foreground" />
					{/if}
					<div class="min-w-0 flex-1">
						<p class="text-sm font-medium">{describeTrigger(trigger)}</p>
						{#if trigger.kind === 'Cron'}
							<p class="text-xs text-muted-foreground">
								<span class="font-mono">{trigger.cronExpression}</span>
								· {t('jobs.trigger.nextAt', { time: formatWhen(trigger.nextFireAt) })}
								{#if trigger.lastFiredAt}
									· {t('jobs.trigger.lastAt', { time: formatWhen(trigger.lastFiredAt) })}
								{/if}
							</p>
						{:else if trigger.kind === 'Webhook'}
							<p class="text-xs text-muted-foreground">
								{trigger.lastFiredAt
									? t('jobs.trigger.lastAt', { time: formatWhen(trigger.lastFiredAt) })
									: t('jobs.webhook.hidden')}
							</p>
						{/if}
					</div>
					<label class="flex items-center gap-1.5 text-xs">
						<input
							type="checkbox"
							class="accent-primary"
							checked={trigger.enabled}
							disabled={busy}
							onchange={(e) => toggle(trigger, e.currentTarget.checked)}
						/>
						{t('jobs.enabled')}
					</label>
					<div class="flex gap-1">
						{#if trigger.kind === 'Cron'}
							<Button
								size="icon"
								variant="ghost"
								aria-label={t('jobs.trigger.edit')}
								onclick={() => startSchedule(trigger)}
							>
								<Pencil />
							</Button>
						{:else if trigger.kind === 'Webhook'}
							<Button
								size="icon"
								variant="ghost"
								aria-label={t('jobs.webhook.rotate')}
								onclick={() => {
									rotating = trigger;
									rotateOpen = true;
								}}
							>
								<RefreshCw />
							</Button>
						{/if}
						<Button
							size="icon"
							variant="ghost"
							aria-label={t('jobs.trigger.delete')}
							onclick={() => {
								removing = trigger;
								removeOpen = true;
							}}
						>
							<Trash2 />
						</Button>
					</div>
				</div>
				{#if editing === trigger.id}
					<div class="flex flex-col gap-3 rounded-md border p-3">
						<CronBuilder id="schedule-{trigger.id}" bind:expression bind:timeZone />
						<div class="flex justify-end gap-2">
							<Button size="sm" variant="ghost" onclick={() => (editing = null)}>
								{t('common.cancel')}
							</Button>
							<Button size="sm" disabled={busy || !expression} onclick={saveSchedule}>
								{t('jobs.trigger.saveSchedule')}
							</Button>
						</div>
					</div>
				{/if}
				{#if revealed?.triggerId === trigger.id}
					<div
						class="flex flex-col gap-2 rounded-md border border-primary/40 bg-primary/5 p-3"
						data-testid="webhook-url"
					>
						<p class="text-xs font-medium">{t('jobs.webhook.once')}</p>
						<div class="flex items-center gap-2">
							<code class="min-w-0 flex-1 truncate rounded bg-surface px-2 py-1 text-xs">
								{revealed.url}
							</code>
							<Button size="sm" variant="outline" onclick={() => copy(revealed!.url)}>
								<Copy />{t('jobs.webhook.copy')}
							</Button>
						</div>
						<p class="text-xs text-muted-foreground">{t('jobs.webhook.curl')}</p>
						<pre {@attach scrollable} class="overflow-x-auto rounded bg-surface p-2 text-xs"><code
								>{curlExample(revealed.url)}</code
							></pre>
						<div class="flex justify-end gap-2">
							<Button size="sm" variant="outline" onclick={() => copy(curlExample(revealed!.url))}>
								<Copy />{t('jobs.webhook.copyCurl')}
							</Button>
							<Button size="sm" variant="ghost" onclick={() => (revealed = null)}>
								{t('jobs.webhook.done')}
							</Button>
						</div>
					</div>
				{/if}
			</li>
		{/each}
	</ul>
</Card>

<Dialog bind:open={rotateOpen} title={t('jobs.webhook.rotateTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('jobs.webhook.rotateTitle')}</h2>
		<p class="text-sm text-muted-foreground">{t('jobs.webhook.rotateBody')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (rotateOpen = false)}>{t('common.cancel')}</Button>
			<Button onclick={rotate}>{t('jobs.webhook.rotate')}</Button>
		</div>
	</div>
</Dialog>

<Dialog bind:open={removeOpen} title={t('jobs.trigger.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('jobs.trigger.deleteTitle')}</h2>
		<p class="text-sm text-muted-foreground">
			{removing ? describeTrigger(removing) : ''}
		</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (removeOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" onclick={remove}>{t('jobs.trigger.delete')}</Button>
		</div>
	</div>
</Dialog>
