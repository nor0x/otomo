<script lang="ts">
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import ReleaseNotes from '#lib/components/settings/release-notes.svelte';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import type { ServerUpdate } from '#lib/api/server-update.ts';

	/**
	 * Settings → About → Server updates (spec 25 §6.2, D69): whether a newer otomo release exists than this server runs,
	 * what is new in it (D84), and how to update this deployment. The server never updates itself.
	 */
	let {
		state,
		checking = false,
		error = null,
		oncheck,
		openExternal
	}: {
		state: ServerUpdate | undefined;
		checking?: boolean;
		error?: string | null;
		oncheck: () => void;
		openExternal: (url: string) => void;
	} = $props();

	const canCheck = $derived(
		!!state && state.status !== 'disabled' && state.status !== 'managedByApp'
	);

	const statusKey = $derived.by((): MessageKey | null => {
		switch (state?.status) {
			case 'notChecked':
				return 'serverUpdate.status.notChecked';
			case 'upToDate':
				return 'serverUpdate.status.upToDate';
			case 'available':
				return 'serverUpdate.status.available';
			case 'failed':
				return 'serverUpdate.status.failed';
			case 'disabled':
				return 'serverUpdate.status.disabled';
			case 'managedByApp':
				return 'serverUpdate.status.managedByApp';
			default:
				return null;
		}
	});
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="server-update">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('serverUpdate.title')}</h2>
		<p class="text-sm text-muted-foreground">{t('serverUpdate.body')}</p>
	</div>

	{#if state && statusKey}
		<p class="text-sm" role="status" data-testid="server-update-status" data-status={state.status}>
			{t(statusKey, {
				current: state.currentVersion,
				latest: state.latestVersion ?? ''
			})}
		</p>
		{#if state.checkedAt}
			<p class="text-xs text-muted-foreground">
				{t('serverUpdate.checkedAt', { time: formatDateTime(state.checkedAt) })}
			</p>
		{/if}

		{#if state.status === 'available' && state.latestVersion && state.releaseNotes}
			<ReleaseNotes version={state.latestVersion} notes={state.releaseNotes} />
		{/if}

		{#if state.status === 'available'}
			<div
				class="flex flex-col gap-2 rounded-md border p-3 text-sm"
				data-testid="server-update-how"
			>
				<p class="font-medium">{t('serverUpdate.how.title')}</p>
				<p>
					{t('serverUpdate.how.backup')}
					<a class="underline" href="/settings/backup">{t('serverUpdate.how.backupLink')}</a>
				</p>
				{#if state.deployment === 'container'}
					<p>{t('serverUpdate.how.container')}</p>
					<pre
						class="overflow-x-auto rounded bg-muted px-2 py-1 font-mono text-xs"
						data-testid="server-update-command">docker compose pull && docker compose up -d</pre>
					<p class="text-xs text-muted-foreground">{t('serverUpdate.how.containerPinned')}</p>
				{:else}
					<p>{t('serverUpdate.how.binary')}</p>
				{/if}
			</div>
		{/if}

		<div class="flex flex-wrap gap-2">
			{#if canCheck}
				<Button
					variant={state.status === 'available' ? 'outline' : 'default'}
					disabled={checking}
					onclick={oncheck}
					data-testid="server-update-check"
				>
					{checking ? t('serverUpdate.checking') : t('serverUpdate.check')}
				</Button>
			{/if}
			{#if state.status === 'available' && state.releaseUrl}
				<Button
					variant="default"
					onclick={() => openExternal(state.releaseUrl!)}
					data-testid="server-update-notes"
				>
					{t('serverUpdate.whatsNew')}
				</Button>
			{/if}
		</div>
		{#if error}
			<p role="alert" class="text-sm text-destructive">{error}</p>
		{/if}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</Card>
