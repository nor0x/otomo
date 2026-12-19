<script lang="ts">
	import { onDestroy } from 'svelte';
	import { useQueryClient } from '@tanstack/svelte-query';
	import type { ResolvedDesign } from '#lib/api/home.ts';
	import DesignPreview from '#lib/components/home-editor/design-preview.svelte';
	import { setupHomeHost } from '#lib/home/home-host.svelte.ts';
	import type { TemplateAllowList } from '#lib/home/sanitize.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';

	// One side of a homeDesign approval (spec 26 §6.10): the design in a home surface with live data, drawn at desktop
	// width and scaled down to the card. It is inert: nothing in it can be clicked, focused or asked for.

	let { design, allowList }: { design: ResolvedDesign; allowList: TemplateAllowList | null } =
		$props();

	/** The width the design is laid out at before it is scaled to the card. */
	const width = 1100;
	const maxHeight = 320;

	const host = setupHomeHost({
		hub: useHub(),
		queryClient: useQueryClient(),
		design: () => design,
		guarded: () => true
	});
	onDestroy(() => host.dispose());

	let outer = $state(0);
	let inner = $state(0);
	const scale = $derived(outer > 0 ? Math.min(1, outer / width) : 0.3);
</script>

<div
	class="relative overflow-hidden rounded-md border bg-background"
	style:height="{Math.min(maxHeight, Math.max(48, inner * scale))}px"
	bind:clientWidth={outer}
	data-testid="approval-home-surface"
>
	<div
		inert
		class="pointer-events-none absolute top-0 left-0 origin-top-left select-none"
		style:width="{width}px"
		style:transform="scale({scale})"
		bind:clientHeight={inner}
	>
		<DesignPreview {design} {allowList} onexternal={() => {}} />
	</div>
</div>
