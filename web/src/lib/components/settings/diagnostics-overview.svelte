<script lang="ts">
	import { Download } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { ApiError } from '#lib/api/errors.ts';
	import { downloadDiagnosticsBundle, getDiagnostics, queryKeys } from '#lib/api/diagnostics.ts';
	import { formatBytes } from '#lib/api/sandboxes.ts';
	import { formatDuration } from '#lib/components/usage/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import ConfirmPasswordDialog from './confirm-password-dialog.svelte';

	// Settings → Diagnostics (spec 18 §7): what `/api/diagnostics` reports, and the diagnostics bundle, which needs the
	// password again (D35) like a backup download.

	const diagnostics = createQuery(() => ({
		queryKey: queryKeys.overview,
		queryFn: getDiagnostics,
		refetchInterval: 10_000
	}));

	let reauthOpen = $state(false);
	let downloading = $state(false);

	async function download() {
		downloading = true;
		try {
			await downloadDiagnosticsBundle();
		} catch (e) {
			if (e instanceof ApiError && e.errorCode === 'reauthentication_required') reauthOpen = true;
			else toast.error(e instanceof ApiError ? e.title : String(e));
		} finally {
			downloading = false;
		}
	}
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="diagnostics-overview">
	<div class="flex flex-wrap items-start justify-between gap-3">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('diagnostics.overview.title')}</h2>
			<p class="text-sm text-muted-foreground">{t('diagnostics.overview.description')}</p>
		</div>
		<Button
			variant="outline"
			onclick={download}
			disabled={downloading}
			data-testid="diagnostics-bundle"
		>
			<Download />{t('diagnostics.bundle.download')}
		</Button>
	</div>

	{#if diagnostics.isError}
		<p role="alert" class="text-sm text-destructive">{diagnostics.error?.message}</p>
	{:else if !diagnostics.data}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else}
		{@const d = diagnostics.data}
		<div class="grid gap-4 md:grid-cols-2">
			<section class="flex flex-col gap-2">
				<h3 class="text-sm font-medium">{t('diagnostics.overview.server')}</h3>
				<dl class="grid grid-cols-[9rem_1fr] gap-x-3 gap-y-1 text-sm">
					<dt class="text-muted-foreground">{t('diagnostics.overview.version')}</dt>
					<dd class="font-mono break-all" data-testid="diagnostics-version">
						{d.versions.serverVersion}{d.versions.commit
							? ` (${d.versions.commit.slice(0, 12)})`
							: ''}
					</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.runtime')}</dt>
					<dd class="break-all">
						{d.versions.runtime} · {d.versions.operatingSystem} · {d.versions.architecture}
					</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.mode')}</dt>
					<dd>{d.versions.mode}</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.uptime')}</dt>
					<dd class="tabular-nums" data-testid="diagnostics-uptime">
						{formatDuration(d.uptimeSeconds * 1000)}
					</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.dataDir')}</dt>
					<dd class="font-mono text-xs break-all">{d.dataDir}</dd>
				</dl>
			</section>
			<section class="flex flex-col gap-2">
				<h3 class="text-sm font-medium">{t('diagnostics.overview.storage')}</h3>
				<dl class="grid grid-cols-[9rem_1fr] gap-x-3 gap-y-1 text-sm tabular-nums">
					<dt class="text-muted-foreground">{t('diagnostics.overview.database')}</dt>
					<dd data-testid="diagnostics-database">
						{d.database.provider}{d.database.sizeBytes !== null
							? ` · ${formatBytes(d.database.sizeBytes)}`
							: ''}
					</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.blobs')}</dt>
					<dd>{formatBytes(d.storage.blobsBytes)}</dd>
					{#if d.storage.knowledgeBytes !== null}
						<dt class="text-muted-foreground">{t('diagnostics.overview.knowledge')}</dt>
						<dd>{formatBytes(d.storage.knowledgeBytes)}</dd>
					{/if}
					<dt class="text-muted-foreground">{t('diagnostics.overview.logs')}</dt>
					<dd>{formatBytes(d.storage.logsBytes)}</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.backups')}</dt>
					<dd>{formatBytes(d.storage.backupsBytes)}</dd>
				</dl>
			</section>
			<section class="flex flex-col gap-2">
				<h3 class="text-sm font-medium">{t('diagnostics.overview.sandboxes')}</h3>
				<dl class="grid grid-cols-[9rem_1fr] gap-x-3 gap-y-1 text-sm">
					<dt class="text-muted-foreground">{t('diagnostics.overview.engine')}</dt>
					<dd class="break-all" data-testid="diagnostics-engine">
						{d.sandboxEngine.provider} · {d.sandboxEngine.status}{d.sandboxEngine.version
							? ` · ${d.sandboxEngine.version}`
							: ''}
					</dd>
					{#if d.sandboxEngine.error}
						<dt class="text-muted-foreground">{t('diagnostics.overview.engineError')}</dt>
						<dd class="break-words text-destructive">{d.sandboxEngine.error}</dd>
					{/if}
					<dt class="text-muted-foreground">{t('diagnostics.overview.sandboxCount')}</dt>
					<dd class="tabular-nums">
						{#if d.sandboxes.length === 0}0{:else}
							{d.sandboxes.map((s) => `${s.status} ${s.count}`).join(' · ')}
						{/if}
					</dd>
				</dl>
			</section>
			<section class="flex flex-col gap-2">
				<h3 class="text-sm font-medium">{t('diagnostics.overview.scheduler')}</h3>
				<dl
					class="grid grid-cols-[9rem_1fr] gap-x-3 gap-y-1 text-sm tabular-nums"
					data-testid="diagnostics-scheduler"
				>
					<dt class="text-muted-foreground">{t('diagnostics.overview.phases')}</dt>
					<dd>
						{t('diagnostics.overview.phasesValue', {
							running: d.scheduler.runningPhases,
							max: d.scheduler.maxConcurrency
						})}
					</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.openTasks')}</dt>
					<dd>
						{t('diagnostics.overview.openTasksValue', {
							pending: d.scheduler.pending,
							running: d.scheduler.running,
							sleeping: d.scheduler.sleeping
						})}
					</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.doneTasks')}</dt>
					<dd>
						{t('diagnostics.overview.doneTasksValue', {
							completed: d.scheduler.completed,
							failed: d.scheduler.failed,
							cancelled: d.scheduler.cancelled
						})}
					</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.droppedLogs')}</dt>
					<dd>{d.logging.droppedEvents}</dd>
					<dt class="text-muted-foreground">{t('diagnostics.overview.otlp')}</dt>
					<dd>
						{d.logging.otlpExport ? t('diagnostics.overview.on') : t('diagnostics.overview.off')}{d
							.logging.captureContent
							? ` · ${t('diagnostics.overview.captureContent')}`
							: ''}
					</dd>
				</dl>
			</section>
		</div>
	{/if}
</Card>

<ConfirmPasswordDialog
	bind:open={reauthOpen}
	reason={t('diagnostics.bundle.reauthReason')}
	onconfirmed={download}
/>
