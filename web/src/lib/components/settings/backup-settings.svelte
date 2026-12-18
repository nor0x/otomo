<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { dateTimeFormat } from '#lib/i18n/format.ts';
	import { Archive, Download, LoaderCircle, Plus, Trash2 } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import {
		backupEvent,
		backupQueryKeys,
		deleteBackup,
		downloadBackup,
		getBackupSchedule,
		listBackups,
		minPassphraseLength,
		saveBackupSchedule,
		startBackup,
		type BackupDto
	} from '#lib/api/backup.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { formatBytes } from '#lib/api/sandboxes.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import ConfirmPasswordDialog from './confirm-password-dialog.svelte';
	import WorkspacePackageSettings from './workspace-package-settings.svelte';

	// Settings → Storage & backup (spec 20 §6.4, ST-08): create a backup (with a passphrase it is encrypted and has
	// the key ring; without one, secrets in it cannot be read), download (fresh authentication, D35), delete, the
	// daily schedule, and how to restore — offline, with `otomo-server restore`.

	const queryClient = useQueryClient();
	const hub = useHub();
	const backups = createQuery(() => ({ queryKey: backupQueryKeys.list, queryFn: listBackups }));
	const schedule = createQuery(() => ({
		queryKey: backupQueryKeys.schedule,
		queryFn: getBackupSchedule
	}));

	$effect(() => {
		const refetch = () => void queryClient.invalidateQueries({ queryKey: backupQueryKeys.list });
		const offs = [hub.on(backupEvent, refetch), hub.onResynced(refetch)];
		return () => offs.forEach((off) => off());
	});

	const dateFormat = dateTimeFormat({
		dateStyle: 'medium',
		timeStyle: 'short'
	});

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : t('settings.saveFailed');
	}

	// Create
	let createOpen = $state(false);
	let passphrase = $state('');
	let repeat = $state('');
	let creating = $state(false);
	let createError = $state('');
	const passphraseError = $derived(
		passphrase && passphrase.length < minPassphraseLength
			? t('backup.passphraseShort', { min: minPassphraseLength })
			: passphrase && repeat && passphrase !== repeat
				? t('backup.passphraseMismatch')
				: ''
	);
	const canCreate = $derived(
		!creating && !passphraseError && (!passphrase || passphrase === repeat)
	);

	function openCreate() {
		passphrase = '';
		repeat = '';
		createError = '';
		createOpen = true;
	}

	async function create(event: SubmitEvent) {
		event.preventDefault();
		if (!canCreate) return;
		creating = true;
		createError = '';
		try {
			await startBackup(passphrase || null);
			createOpen = false;
			passphrase = '';
			repeat = '';
			toast.success(t('backup.started'));
			await queryClient.invalidateQueries({ queryKey: backupQueryKeys.list });
		} catch (e) {
			createError = message(e);
		} finally {
			creating = false;
		}
	}

	// Download, with the password asked again when the server wants a fresh authentication.
	let reauthOpen = $state(false);
	let pending = $state<BackupDto | null>(null);

	async function download(backup: BackupDto) {
		try {
			await downloadBackup(backup);
		} catch (e) {
			if (e instanceof ApiError && e.errorCode === 'reauthentication_required') {
				pending = backup;
				reauthOpen = true;
			} else {
				toast.error(message(e));
			}
		}
	}

	// Delete
	let deleting = $state<BackupDto | null>(null);
	async function remove() {
		const backup = deleting;
		if (!backup) return;
		try {
			await deleteBackup(backup.id);
			deleting = null;
			toast.success(t('backup.deleted'));
			await queryClient.invalidateQueries({ queryKey: backupQueryKeys.list });
		} catch (e) {
			toast.error(message(e));
		}
	}

	// Schedule
	let enabled = $state(false);
	let time = $state('03:00');
	let keep = $state(7);
	let schedulePassphrase = $state('');
	let clearPassphrase = $state(false);
	let savingSchedule = $state(false);
	let scheduleError = $state('');
	let loadedEtag = '';

	$effect(() => {
		const data = schedule.data;
		if (!data || data.etag === loadedEtag) return;
		loadedEtag = data.etag;
		enabled = data.schedule.enabled;
		time = data.schedule.time;
		keep = data.schedule.keep;
		schedulePassphrase = '';
		clearPassphrase = false;
	});

	async function saveSchedule(event: SubmitEvent) {
		event.preventDefault();
		if (!schedule.data) return;
		if (schedulePassphrase && schedulePassphrase.length < minPassphraseLength) {
			scheduleError = t('backup.passphraseShort', { min: minPassphraseLength });
			return;
		}
		savingSchedule = true;
		scheduleError = '';
		try {
			const saved = await saveBackupSchedule(schedule.data.etag, {
				enabled,
				time,
				keep,
				passphrase: schedulePassphrase || null,
				clearPassphrase
			});
			queryClient.setQueryData(backupQueryKeys.schedule, saved);
			toast.success(t('backup.scheduleSaved'));
		} catch (e) {
			scheduleError = message(e);
			await queryClient.invalidateQueries({ queryKey: backupQueryKeys.schedule });
		} finally {
			savingSchedule = false;
		}
	}
</script>

<div class="flex flex-col gap-6" data-testid="backup-settings">
	<Card class="flex flex-col gap-4 p-5">
		<div class="flex flex-wrap items-start justify-between gap-3">
			<div class="flex min-w-0 flex-col gap-1">
				<h2 class="text-base font-semibold">{t('backup.title')}</h2>
				<p class="text-sm text-muted-foreground">{t('backup.body')}</p>
			</div>
			<Button size="sm" onclick={openCreate} data-testid="backup-create">
				<Plus />{t('backup.create')}
			</Button>
		</div>

		{#if backups.isError}
			<p role="alert" class="text-sm text-destructive">{backups.error?.message}</p>
		{:else if backups.data && backups.data.length === 0}
			<EmptyState icon={Archive} title={t('backup.emptyTitle')} body={t('backup.emptyBody')} />
		{:else if backups.data}
			<ul class="flex flex-col divide-y rounded-md border">
				{#each backups.data as backup (backup.id)}
					<li
						class="flex items-start gap-3 px-3 py-3"
						data-testid="backup-row"
						data-status={backup.status}
					>
						<div class="flex min-w-0 flex-1 flex-col gap-1">
							<span class="font-mono text-sm break-all">{backup.fileName}</span>
							<span
								class="flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted-foreground"
							>
								<span>{dateFormat.format(new Date(backup.createdAt))}</span>
								{#if backup.status === 'Completed'}<span>{formatBytes(backup.sizeBytes)}</span>{/if}
								{#if backup.encrypted}<Badge>{t('backup.encrypted')}</Badge>{/if}
								{#if !backup.includesKeys}<Badge>{t('backup.noKeys')}</Badge>{/if}
								{#if backup.scheduled}<Badge>{t('backup.scheduled')}</Badge>{/if}
							</span>
							{#if backup.status === 'Running'}
								<span class="flex items-center gap-1 text-xs text-muted-foreground">
									<LoaderCircle class="size-3 animate-spin" />{t('backup.running')}
								</span>
							{:else if backup.status === 'Failed'}
								<span role="alert" class="text-xs text-destructive">
									{t('backup.failed', { error: backup.error ?? '' })}
								</span>
							{/if}
							{#if backup.databaseProvider !== 'Sqlite'}
								<span class="text-xs text-muted-foreground">{t('backup.postgresNote')}</span>
							{/if}
						</div>
						{#if backup.status === 'Completed'}
							<Button
								variant="ghost"
								size="icon"
								aria-label={t('backup.downloadOf', { name: backup.fileName })}
								title={t('backup.download')}
								onclick={() => download(backup)}
								data-testid="backup-download"
							>
								<Download />
							</Button>
						{/if}
						{#if backup.status !== 'Running'}
							<Button
								variant="ghost"
								size="icon"
								aria-label={t('backup.deleteOf', { name: backup.fileName })}
								title={t('backup.delete')}
								onclick={() => (deleting = backup)}
								data-testid="backup-delete"
							>
								<Trash2 />
							</Button>
						{/if}
					</li>
				{/each}
			</ul>
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	</Card>

	<Card class="flex flex-col gap-4 p-5">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('backup.schedule')}</h2>
			<p class="text-sm text-muted-foreground">
				{t('backup.scheduleBody', { zone: schedule.data?.schedule.timeZone ?? '' })}
			</p>
		</div>
		<form class="flex flex-col gap-4" onsubmit={saveSchedule} data-testid="backup-schedule">
			<label class="flex items-center gap-2 text-sm">
				<input type="checkbox" bind:checked={enabled} data-testid="backup-schedule-enabled" />
				{t('backup.scheduleEnabled')}
			</label>
			<div class="grid gap-4 sm:grid-cols-2">
				<div class="flex flex-col gap-1.5">
					<Label for="backup-time">{t('backup.time')}</Label>
					<Input id="backup-time" type="time" bind:value={time} required />
				</div>
				<div class="flex flex-col gap-1.5">
					<Label for="backup-keep">{t('backup.keep')}</Label>
					<Input id="backup-keep" type="number" min={1} max={30} bind:value={keep} required />
				</div>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="backup-schedule-passphrase">
					{schedule.data?.schedule.hasPassphrase
						? t('backup.schedulePassphraseReplace')
						: t('backup.schedulePassphrase')}
				</Label>
				<Input
					id="backup-schedule-passphrase"
					type="password"
					autocomplete="new-password"
					bind:value={schedulePassphrase}
					disabled={clearPassphrase}
				/>
				<p class="text-xs text-muted-foreground">
					{schedule.data?.schedule.hasPassphrase
						? t('backup.schedulePassphraseStored')
						: t('backup.schedulePassphraseNone')}
				</p>
				{#if schedule.data?.schedule.hasPassphrase}
					<label class="flex items-center gap-2 text-sm">
						<input type="checkbox" bind:checked={clearPassphrase} />
						{t('backup.schedulePassphraseClear')}
					</label>
				{/if}
			</div>
			{#if scheduleError}<p role="alert" class="text-sm text-destructive">{scheduleError}</p>{/if}
			<div class="flex justify-end">
				<Button
					type="submit"
					disabled={savingSchedule || !schedule.data}
					data-testid="backup-schedule-save"
				>
					{t('backup.scheduleSave')}
				</Button>
			</div>
		</form>
	</Card>

	<Card class="flex flex-col gap-2 p-5">
		<h2 class="text-base font-semibold">{t('backup.restore')}</h2>
		<p class="text-sm text-muted-foreground">{t('backup.restoreBody')}</p>
		<pre {@attach scrollable} class="overflow-x-auto rounded-md bg-muted p-3 text-xs"><code
				>otomo-server restore &lt;archive&gt; --passphrase-file &lt;file&gt; --data-dir &lt;dir&gt;</code
			></pre>
	</Card>

	<WorkspacePackageSettings />
</div>

<Dialog bind:open={createOpen} title={t('backup.create')} class="max-h-[85vh] overflow-y-auto p-5">
	<form class="flex flex-col gap-4" onsubmit={create} data-testid="backup-create-dialog">
		<h2 class="text-base font-semibold">{t('backup.create')}</h2>
		<div class="flex flex-col gap-1.5">
			<Label for="backup-passphrase">{t('backup.passphrase')}</Label>
			<Input
				id="backup-passphrase"
				type="password"
				autocomplete="new-password"
				bind:value={passphrase}
			/>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="backup-passphrase-repeat">{t('backup.passphraseRepeat')}</Label>
			<Input
				id="backup-passphrase-repeat"
				type="password"
				autocomplete="new-password"
				bind:value={repeat}
				disabled={!passphrase}
				aria-invalid={!!passphraseError}
			/>
			{#if passphraseError}<p class="text-xs text-destructive">{passphraseError}</p>{/if}
		</div>
		<p
			class="rounded-md border p-3 text-sm {passphrase
				? 'text-muted-foreground'
				: 'border-amber-500/50 bg-amber-500/10'}"
			data-testid="backup-warning"
		>
			{passphrase ? t('backup.withPassphrase') : t('backup.withoutPassphrase')}
		</p>
		{#if createError}<p role="alert" class="text-sm text-destructive">{createError}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (createOpen = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={!canCreate} data-testid="backup-create-submit">
				{t('backup.createSubmit')}
			</Button>
		</div>
	</form>
</Dialog>

<Dialog
	bind:open={() => deleting !== null, (v) => !v && (deleting = null)}
	title={t('backup.deleteTitle')}
	class="p-5"
>
	<div class="flex flex-col gap-3">
		<h2 class="text-base font-semibold">{t('backup.deleteTitle')}</h2>
		<p class="text-sm break-all text-muted-foreground">{deleting?.fileName}</p>
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (deleting = null)}>{t('common.cancel')}</Button>
			<Button variant="destructive" onclick={remove} data-testid="backup-delete-confirm">
				{t('backup.delete')}
			</Button>
		</div>
	</div>
</Dialog>

<ConfirmPasswordDialog
	bind:open={reauthOpen}
	reason={t('backup.reauthReason')}
	onconfirmed={async () => {
		const backup = pending;
		pending = null;
		if (backup) await download(backup);
	}}
/>
