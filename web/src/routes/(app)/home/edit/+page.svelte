<script lang="ts">
	import { page } from '$app/state';
	import HomeEditor from '#lib/components/home-editor/home-editor.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The home design editor (spec 26 §6.4): /home/edit?design=<name> or ?theme=<name> for an item of the local pack,
	// with an optional tab and file (`&tab=code&file=designs/x.liquid`).

	const tabs = ['layout', 'theme', 'code', 'history'] as const;
	const namePattern = /^[a-z0-9][a-z0-9-]{0,39}$/;

	const target = $derived.by(() => {
		const params = page.url.searchParams;
		const design = params.get('design');
		const theme = params.get('theme');
		if (design && namePattern.test(design)) return { kind: 'design' as const, name: design };
		if (theme && namePattern.test(theme)) return { kind: 'theme' as const, name: theme };
		return null;
	});
	const tab = $derived(tabs.find((value) => value === page.url.searchParams.get('tab')) ?? null);
	const file = $derived(page.url.searchParams.get('file'));
</script>

<svelte:head><title>{t('homeEditor.pageTitle')} · otomo</title></svelte:head>

{#if target}
	{#key `${target.kind}:${target.name}`}
		<HomeEditor kind={target.kind} name={target.name} {tab} {file} />
	{/key}
{:else}
	<p class="p-6 text-sm text-muted-foreground">{t('homeEditor.noTarget')}</p>
{/if}
