<script lang="ts">
	import type { Snippet } from 'svelte';
	import { t } from '#lib/i18n/t.ts';

	// A page's title bar. `library` adds the breadcrumb "Library ›" of the Library's pages (spec 23 §7.7).

	let {
		title,
		actions,
		library = false
	}: { title: string; actions?: Snippet; library?: boolean } = $props();
</script>

<svelte:head><title>{title} · otomo</title></svelte:head>

<header class="flex items-center justify-between gap-4 border-b px-4 py-3 sm:px-6 lg:pr-14">
	<div class="flex min-w-0 items-baseline gap-1.5">
		{#if library}
			<nav aria-label={t('library.breadcrumb')} class="shrink-0 text-sm text-muted-foreground">
				<a
					href="/library"
					class="hover:text-foreground hover:underline"
					data-testid="library-crumb"
				>
					{t('nav.library')}
				</a>
				<span aria-hidden="true">›</span>
			</nav>
		{/if}
		<h1 class="truncate text-lg font-semibold">{title}</h1>
	</div>
	{@render actions?.()}
</header>
