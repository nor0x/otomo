<script lang="ts">
	import { onMount } from 'svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import ReleaseNotes from '#lib/components/settings/release-notes.svelte';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { appUpdateWatch, type AppUpdateWatch } from '#lib/native/app-update.svelte.ts';
	import { getBridge } from '#lib/native/index.ts';

	/**
	 * Settings → This device → Updates, desktop apps only (spec 24 §7, D68): the version, where an update is, one button
	 * (check, or restart to update), what is new in the update found (D84) and the automatic setting. Copies that cannot
	 * update themselves say why and link the releases page.
	 */
	let {
		watch = appUpdateWatch(getBridge()),
		openExternal = (url: string) => getBridge().openExternal(url)
	}: {
		watch?: AppUpdateWatch;
		openExternal?: (url: string) => Promise<void>;
	} = $props();

	onMount(() => watch.start());

	const state = $derived(watch.state);
	const busy = $derived(
		state?.status === 'checking' || state?.status === 'downloading' || state?.status === 'applying'
	);

	const statusKey = $derived.by((): MessageKey | null => {
		switch (state?.status) {
			case 'checking':
				return 'update.status.checking';
			case 'upToDate':
				return 'update.status.upToDate';
			case 'downloading':
				return 'update.status.downloading';
			case 'ready':
				return 'update.status.ready';
			case 'applying':
				return 'update.status.applying';
			case 'failed':
				return 'update.status.failed';
			default:
				return null;
		}
	});

	const supportKey = $derived.by((): MessageKey | null => {
		switch (state?.support) {
			case 'notInstalled':
				return 'update.support.notInstalled';
			case 'managedElsewhere':
				return 'update.support.managedElsewhere';
			case 'disabled':
				return 'update.support.disabled';
			default:
				return null;
		}
	});
</script>

{#if state && state.support !== 'unavailable'}
	<Card class="flex flex-col gap-4 p-5" data-testid="app-update-settings">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('update.title')}</h2>
			<p class="text-sm text-muted-foreground">
				{t('update.version', { version: state.currentVersion })}
			</p>
		</div>
		{#if state.support === 'supported'}
			<div class="flex flex-col gap-2">
				{#if statusKey}
					<p class="text-sm" role="status" data-testid="app-update-status">
						{t(statusKey, {
							version: state.availableVersion ?? '',
							progress: state.progress ?? 0
						})}
					</p>
				{/if}
				{#if state.status === 'downloading'}
					<div
						class="h-1.5 w-full overflow-hidden rounded-full bg-muted"
						role="progressbar"
						aria-label={t('update.progress')}
						aria-valuemin={0}
						aria-valuemax={100}
						aria-valuenow={state.progress ?? 0}
					>
						<div
							class="h-full bg-primary transition-[width]"
							style:width="{state.progress ?? 0}%"
						></div>
					</div>
				{/if}
				<div class="flex flex-wrap items-center gap-3">
					{#if state.status === 'ready' || state.status === 'applying'}
						<Button
							data-testid="app-update-restart"
							disabled={state.status === 'applying'}
							onclick={() => void watch.apply()}
						>
							{t('update.restart')}
						</Button>
					{:else}
						<Button
							variant="outline"
							data-testid="app-update-check"
							disabled={busy}
							onclick={() => void watch.check()}
						>
							{t('update.check')}
						</Button>
					{/if}
					{#if state.checkedAt}
						<span class="text-xs text-muted-foreground">
							{t('update.checkedAt', { time: formatDateTime(state.checkedAt) })}
						</span>
					{/if}
				</div>
				{#if watch.error}
					<p class="text-xs text-destructive" role="alert">
						{t(watch.error === 'locked' ? 'update.error.locked' : 'update.error.failed')}
					</p>
				{/if}
			</div>
			{#if state.availableVersion && state.releaseNotes}
				<ReleaseNotes version={state.availableVersion} notes={state.releaseNotes} />
			{/if}
			<div class="flex flex-col gap-1.5">
				<label class="flex items-center gap-2 text-sm font-medium">
					<input
						type="checkbox"
						class="accent-primary"
						data-testid="app-update-automatic"
						checked={state.automatic}
						onchange={(e) => void watch.setAutomatic(e.currentTarget.checked)}
					/>
					{t('update.automatic')}
				</label>
				<p class="text-xs text-muted-foreground">{t('update.automatic.help')}</p>
			</div>
		{:else}
			<div class="flex flex-col gap-2">
				{#if supportKey}
					<p class="text-sm text-muted-foreground">{t(supportKey)}</p>
				{/if}
				{#if state.releaseUrl}
					<div>
						<Button
							variant="outline"
							data-testid="app-update-download"
							onclick={() => void openExternal(state.releaseUrl!)}
						>
							{t('update.download')}
						</Button>
					</div>
				{/if}
			</div>
		{/if}
	</Card>
{/if}
