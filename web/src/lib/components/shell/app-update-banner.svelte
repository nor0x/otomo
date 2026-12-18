<script lang="ts">
	import { onMount } from 'svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { appUpdateWatch, canUpdate, type AppUpdateWatch } from '#lib/native/app-update.svelte.ts';
	import { getBridge } from '#lib/native/index.ts';

	/**
	 * The shell's banner once an app update is ready (spec 24 §7): one click restarts into the new version; "Later" hides
	 * it until the next app run. Nothing outside the desktop apps.
	 */
	let { watch = appUpdateWatch(getBridge()) }: { watch?: AppUpdateWatch } = $props();

	onMount(() => watch.start());

	const state = $derived(watch.state);
	const shown = $derived(
		canUpdate(state) &&
			!watch.dismissed &&
			(state?.status === 'ready' || state?.status === 'applying')
	);
</script>

{#if shown && state}
	<div
		class="flex flex-wrap items-center gap-3 border-b bg-primary/10 px-4 py-2 text-sm lg:pr-14"
		role="status"
		data-testid="app-update-banner"
	>
		<span class="min-w-0 flex-1">
			{state.status === 'applying'
				? t('update.status.applying')
				: t('update.banner', { version: state.availableVersion ?? '' })}
		</span>
		{#if watch.error}
			<span class="text-xs text-destructive">{t('update.error.failed')}</span>
		{/if}
		<Button size="sm" disabled={state.status === 'applying'} onclick={() => void watch.apply()}>
			{t('update.restart')}
		</Button>
		{#if state.status !== 'applying'}
			<Button size="sm" variant="ghost" onclick={() => (watch.dismissed = true)}>
				{t('update.later')}
			</Button>
		{/if}
	</div>
{/if}
