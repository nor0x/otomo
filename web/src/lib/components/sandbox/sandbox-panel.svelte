<script lang="ts">
	import { formatDateTime, formatTime } from '#lib/i18n/format.ts';
	import { onMount } from 'svelte';
	import {
		Archive,
		CircleAlert,
		Play,
		RefreshCw,
		RotateCcw,
		Square,
		Trash2,
		Wrench
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import {
		allowedCommands,
		deleteSandboxData,
		exportSandbox,
		formatBytes,
		getSandbox,
		listLogs,
		queryKeys,
		runCommand,
		type SandboxCommand,
		type SandboxLog,
		type SandboxStatusEvent
	} from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';
	import SandboxStatus from './sandbox-status.svelte';

	// The agent's sandbox (spec 09 §7): status, start/stop/restart/rebuild, "update available", resources, delete
	// data, export and logs. Progress arrives as `sandbox.status` events.

	let { sandboxId }: { sandboxId: string } = $props();

	const hub = useHub();
	const queryClient = useQueryClient();
	const detail = createQuery(() => ({
		queryKey: queryKeys.sandbox(sandboxId),
		queryFn: () => getSandbox(sandboxId)
	}));

	let stage = $state<string | null>(null);
	let busy = $state(false);
	let deleteOpen = $state(false);
	let exportOpen = $state(false);
	let logsOpen = $state(false);
	let logs = $state<SandboxLog[]>([]);
	let logsCursor = $state<string | null>(null);

	const sandbox = $derived(detail.data?.sandbox ?? null);
	const commands = $derived(allowedCommands(sandbox?.status));

	onMount(() =>
		hub.on<SandboxStatusEvent>('sandbox.status', (event) => {
			if (event.data.sandboxId !== sandboxId) return;
			stage = event.data.stage;
			void queryClient.invalidateQueries({ queryKey: queryKeys.sandbox(sandboxId) });
			void queryClient.invalidateQueries({ queryKey: ['sandboxes'] });
			if (logsOpen) void loadLogs(true);
		})
	);

	async function act(action: () => Promise<unknown>, done?: string) {
		busy = true;
		try {
			await action();
			if (done) toast.success(done);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
			await queryClient.invalidateQueries({ queryKey: queryKeys.sandbox(sandboxId) });
		}
	}

	const commandIcons = { start: Play, stop: Square, restart: RotateCcw, rebuild: Wrench };

	function command(cmd: SandboxCommand) {
		void act(() => runCommand(sandboxId, cmd), t(`sandbox.command.${cmd}.started`));
	}

	async function loadLogs(reset = false) {
		try {
			const page = await listLogs(sandboxId, reset ? undefined : (logsCursor ?? undefined));
			logs = reset ? page.items : [...logs, ...page.items];
			logsCursor = page.nextCursor ?? null;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		}
	}
</script>

<div class="flex flex-col gap-4" data-testid="sandbox-panel">
	{#if detail.isError}
		<p role="alert" class="text-sm text-destructive">
			{detail.error instanceof ApiError ? detail.error.title : detail.error?.message}
		</p>
	{:else if !sandbox}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else}
		<div class="flex flex-wrap items-center gap-2">
			<SandboxStatus status={sandbox.status} {stage} />
			{#if sandbox.templateName}
				<span class="text-xs text-muted-foreground">
					{t('sandbox.panel.template', { name: sandbox.templateName })}
				</span>
			{/if}
			<span class="flex-1"></span>
			{#each commands as cmd (cmd)}
				{@const Icon = commandIcons[cmd]}
				<Button size="sm" variant="outline" disabled={busy} onclick={() => command(cmd)}>
					<Icon />{t(`sandbox.command.${cmd}`)}
				</Button>
			{/each}
		</div>

		{#if sandbox.status === 'Failed' && sandbox.lastErrorMessage}
			<div
				role="alert"
				class="flex items-start gap-2 rounded-md border border-destructive/50 bg-destructive/10 p-3 text-sm"
			>
				<CircleAlert class="mt-0.5 size-4 shrink-0 text-destructive" />
				<div class="flex min-w-0 flex-col gap-1">
					<span class="font-medium">{sandbox.lastErrorCode}</span>
					<pre class="font-mono text-xs whitespace-pre-wrap">{sandbox.lastErrorMessage}</pre>
				</div>
			</div>
		{/if}

		{#if sandbox.updateAvailable}
			<div
				class="flex flex-wrap items-center gap-2 rounded-md border border-status-waiting/50 bg-status-waiting/10 p-3 text-sm"
				data-testid="sandbox-update"
			>
				<span class="flex-1">{t('sandbox.panel.updateAvailable')}</span>
				<Button size="sm" variant="outline" disabled={busy} onclick={() => command('rebuild')}>
					<Wrench />{t('sandbox.command.rebuild')}
				</Button>
			</div>
		{/if}

		<dl class="grid grid-cols-2 gap-x-4 gap-y-1 text-sm sm:grid-cols-4">
			<dt class="text-muted-foreground">{t('sandbox.panel.cpu')}</dt>
			<dd>{sandbox.resources.cpuLimit ?? '–'}</dd>
			<dt class="text-muted-foreground">{t('sandbox.panel.memory')}</dt>
			<dd>{sandbox.resources.memoryMb ? `${sandbox.resources.memoryMb} MB` : '–'}</dd>
			<dt class="text-muted-foreground">{t('sandbox.panel.disk')}</dt>
			<dd>{formatBytes(sandbox.volumeSizeBytes)}</dd>
			<dt class="text-muted-foreground">{t('sandbox.panel.lastActive')}</dt>
			<dd>{sandbox.lastActiveAt ? formatDateTime(sandbox.lastActiveAt) : '–'}</dd>
		</dl>

		<div class="flex flex-wrap gap-2">
			<Button size="sm" variant="ghost" disabled={busy} onclick={() => (exportOpen = true)}>
				<Archive />{t('sandbox.panel.export')}
			</Button>
			<Button
				size="sm"
				variant="ghost"
				class="text-destructive"
				disabled={busy}
				onclick={() => (deleteOpen = true)}
			>
				<Trash2 />{t('sandbox.panel.deleteData')}
			</Button>
		</div>

		<details
			class="rounded-md border p-3 text-sm"
			ontoggle={(event) => {
				logsOpen = event.currentTarget.open;
				if (logsOpen) void loadLogs(true);
			}}
		>
			<summary class="cursor-pointer font-medium">{t('sandbox.panel.logs')}</summary>
			<div class="mt-2 flex flex-col gap-1">
				<div class="flex justify-end">
					<Button
						size="icon"
						variant="ghost"
						aria-label={t('sandbox.panel.refreshLogs')}
						onclick={() => void loadLogs(true)}
					>
						<RefreshCw />
					</Button>
				</div>
				<ol class="max-h-72 overflow-y-auto font-mono text-xs" data-testid="sandbox-logs">
					{#each logs as log (log.id)}
						<li class="flex gap-2 border-b py-0.5 last:border-0">
							<time class="shrink-0 text-muted-foreground" datetime={log.timestamp}>
								{formatTime(log.timestamp)}
							</time>
							<span class="shrink-0">{log.level}</span>
							<span class="break-all whitespace-pre-wrap">{log.message}</span>
						</li>
					{:else}
						<li class="text-muted-foreground">{t('sandbox.panel.noLogs')}</li>
					{/each}
				</ol>
				{#if logsCursor}
					<Button size="sm" variant="ghost" onclick={() => void loadLogs()}>
						{t('sandbox.panel.olderLogs')}
					</Button>
				{/if}
			</div>
		</details>
	{/if}
</div>

<Dialog bind:open={deleteOpen} title={t('sandbox.panel.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('sandbox.panel.deleteTitle')}</h2>
		<p class="text-sm">{t('sandbox.panel.deleteBody')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button
				variant="destructive"
				disabled={busy}
				onclick={async () => {
					await act(() => deleteSandboxData(sandboxId), t('sandbox.panel.deleted'));
					deleteOpen = false;
				}}
			>
				{t('sandbox.panel.deleteData')}
			</Button>
		</div>
	</div>
</Dialog>

<Dialog bind:open={exportOpen} title={t('sandbox.panel.exportTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('sandbox.panel.exportTitle')}</h2>
		<p class="text-sm">{t('sandbox.panel.exportBody')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (exportOpen = false)}>{t('common.cancel')}</Button>
			<Button
				disabled={busy}
				onclick={async () => {
					await act(() => exportSandbox(sandboxId));
					exportOpen = false;
				}}
			>
				{t('sandbox.panel.export')}
			</Button>
		</div>
	</div>
</Dialog>
