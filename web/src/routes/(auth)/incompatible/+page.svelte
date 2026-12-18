<script lang="ts">
	import { goto } from '$app/navigation';
	import { compatibility } from '#lib/api/compat.ts';
	import { getConnection } from '#lib/api/client.ts';
	import AppUpdateSettings from '#lib/components/settings/app-update-settings.svelte';
	import IncompatibleScreen from '#lib/components/shell/incompatible-screen.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { getBridge } from '#lib/native/index.ts';
	import { session } from '#lib/state/session.svelte.ts';

	// Spec 25 §6.4: the guard sends every route here while this SPA and its server do not fit.
	const meta = $derived(session.meta);
	const compat = $derived(meta ? compatibility(meta) : 'ok');
	const host = $derived.by(() => {
		const base = getConnection().baseUrl || location.origin;
		try {
			return new URL(base).host;
		} catch {
			return base;
		}
	});
</script>

<svelte:head><title>{t('incompatible.pageTitle')}</title></svelte:head>

{#if meta && compat !== 'ok'}
	<IncompatibleScreen
		{compat}
		{host}
		serverVersion={meta.serverVersion}
		apiVersion={meta.apiVersion}
		minClientApiVersion={meta.minClientApiVersion}
		platform={getBridge().platform}
		onreload={() => location.reload()}
		onswitch={() => void goto('/connect')}
	>
		{#snippet appUpdate()}
			<AppUpdateSettings />
		{/snippet}
	</IncompatibleScreen>
{/if}
