<script lang="ts">
	import { CircleAlert, RotateCcw } from '@lucide/svelte';
	import type { GridBlock } from '#lib/home/design.ts';
	import { t } from '#lib/i18n/t.ts';
	import { builtInBlocks } from './blocks.ts';
	import ScriptBlock from './blocks/script-block.svelte';

	// One block of a design in its frame (spec 26 §4.4): `card` (the theme's card), `bare` (title, no card) or `none`.
	// A block that throws shows an error frame with Retry; the rest of the design keeps rendering (§6.1).

	let { block, fixed = false }: { block: GridBlock; fixed?: boolean } = $props();

	const Block = $derived(builtInBlocks[block.type]);
</script>

<div
	class={['home-block flex min-h-0 min-w-0 flex-1 flex-col', block.class]}
	class:home-card={block.frame === 'card'}
	class:overflow-auto={fixed}
	data-block-id={block.id}
	data-block-type={block.type}
	data-frame={block.frame}
	data-testid="home-block"
>
	{#if block.title && block.frame !== 'none'}
		<h2 class="mb-2 text-xs font-semibold tracking-wide text-muted-foreground uppercase">
			{block.title}
		</h2>
	{/if}
	<svelte:boundary>
		{#if block.type.startsWith('script:')}
			<ScriptBlock options={block.options} type={block.type} id={block.id} />
		{:else if Block}
			<Block options={block.options} type={block.type} />
		{:else}
			<p class="text-sm text-muted-foreground" data-testid="home-block-unavailable">
				{t('home.block.unavailable', { type: block.type })}
			</p>
		{/if}
		{#snippet failed(error, reset)}
			<div
				class="flex flex-col items-start gap-2 text-sm"
				role="alert"
				data-testid="home-block-error"
			>
				<p class="flex items-center gap-2 text-destructive">
					<CircleAlert class="size-4" />{t('home.block.failed', { type: block.type })}
				</p>
				<p class="text-xs text-muted-foreground">
					{error instanceof Error ? error.message : String(error)}
				</p>
				<button type="button" class="flex items-center gap-1 text-xs underline" onclick={reset}>
					<RotateCcw class="size-3" />{t('home.block.retry')}
				</button>
			</div>
		{/snippet}
	</svelte:boundary>
</div>

<style>
	.home-card {
		border: 1px solid var(--border);
		border-radius: var(--radius);
		background: var(--surface);
		color: var(--surface-foreground);
		box-shadow: var(--home-shadow, none);
		padding: 0.75rem;
	}
</style>
