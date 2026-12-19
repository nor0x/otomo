<script lang="ts">
	import type { ResolvedDesign } from '#lib/api/home.ts';
	import HomeGrid from '#lib/components/home-surface/home-grid.svelte';
	import HomeSurface from '#lib/components/home-surface/home-surface.svelte';
	import HomeTemplate from '#lib/components/home-surface/home-template.svelte';
	import { DesignError, parseGridLayout } from '#lib/home/design.ts';
	import type { TemplateAllowList } from '#lib/home/sanitize.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The editor's live preview (spec 26 §6.4): the draft design as the server resolved it, in a home surface, at
	// full width or phone width. Errors show inline instead of falling back to Room.

	let {
		design,
		allowList,
		phone = false,
		onexternal
	}: {
		design: ResolvedDesign;
		allowList: TemplateAllowList | null;
		phone?: boolean;
		onexternal: (url: string) => void;
	} = $props();

	let renderError = $state<string | null>(null);
	$effect(() => {
		void design;
		renderError = null;
	});

	const kind = $derived((design.layout as { kind?: string } | null)?.kind);
	const grid = $derived.by(() => {
		if (kind === 'template') return null;
		try {
			return { layout: parseGridLayout(design.layout), error: null };
		} catch (error) {
			return { layout: null, error: error instanceof DesignError ? error.message : String(error) };
		}
	});
</script>

<div
	class={cn(phone ? 'mx-auto w-[390px] overflow-hidden rounded-xl border shadow' : 'w-full')}
	data-testid="home-editor-preview"
>
	{#if renderError || grid?.error}
		<p class="p-4 text-sm text-destructive" role="alert">
			{t('homeEditor.preview.error', { reason: renderError ?? grid?.error ?? '' })}
		</p>
	{:else}
		<HomeSurface theme={design.theme} css={design.css}>
			<svelte:boundary
				onerror={(error) => (renderError = error instanceof Error ? error.message : String(error))}
			>
				<div class="p-4 sm:p-6">
					{#if grid?.layout}
						{#if phone && grid.layout.phone === 'fallback'}
							<p class="text-sm text-muted-foreground">
								{t('homeEditor.grid.phoneFallbackNote')}
							</p>
						{:else}
							<HomeGrid layout={grid.layout} {phone} />
						{/if}
					{:else if design.template && allowList}
						<HomeTemplate
							source={design.template}
							options={(design.options ?? {}) as Record<string, unknown>}
							{allowList}
							assets={design.assets}
							onerror={(reason: string) => (renderError = reason)}
							{onexternal}
						/>
					{:else}
						<p class="text-sm text-muted-foreground" aria-busy="true">{t('common.loading')}</p>
					{/if}
				</div>
			</svelte:boundary>
		</HomeSurface>
	{/if}
</div>
