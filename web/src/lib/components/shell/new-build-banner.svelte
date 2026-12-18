<script lang="ts">
	import { updated } from '$app/state';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { getBridge } from '#lib/native/index.ts';

	/**
	 * A tab that was open while the server got a new build (spec 25 §6.3, D69): SvelteKit sees the changed
	 * `_app/version.json`; the banner offers a reload, and the root layout makes the next navigation a full page load.
	 * Browser only: in the native apps the SPA comes with the app.
	 */
	let {
		version = updated,
		native = getBridge().isNative,
		onreload = () => location.reload()
	}: {
		version?: { readonly current: boolean };
		native?: boolean;
		onreload?: () => void;
	} = $props();
</script>

{#if !native && version.current}
	<div
		class="flex flex-wrap items-center gap-3 border-b bg-primary/10 px-4 py-2 text-sm lg:pr-14"
		role="status"
		data-testid="new-build-banner"
	>
		<span class="min-w-0 flex-1">{t('newBuild.banner')}</span>
		<Button size="sm" onclick={onreload} data-testid="new-build-reload">
			{t('newBuild.reload')}
		</Button>
	</div>
{/if}
