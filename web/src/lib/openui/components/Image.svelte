<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import ServerImage from '#lib/components/common/server-image.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { getOpenUiHost, imageUrl } from '../host.ts';

	let { props }: ComponentRenderProps<PropsOf<'Image'>> = $props();

	const host = getOpenUiHost();
	const src = $derived(imageUrl(host, props.src));
</script>

<figure class="min-w-0" data-ou="Image">
	{#if src}
		<ServerImage url={src} alt={props.alt} class="max-h-96 rounded-md" />
	{:else}
		<span class="text-sm text-muted-foreground">{t('markdown.image', { alt: props.alt })}</span>
	{/if}
	{#if props.caption}<figcaption class="mt-1 text-xs text-muted-foreground">
			{props.caption}
		</figcaption>{/if}
</figure>
