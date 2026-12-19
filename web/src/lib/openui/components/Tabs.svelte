<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Tabs'>> = $props();

	const id = $props.id();
	let selected = $state(0);
	const active = $derived(Math.min(selected, Math.max(0, props.tabs.length - 1)));
</script>

<div class="min-w-0" data-ou="Tabs">
	<div role="tablist" class="flex flex-wrap gap-1 border-b">
		{#each props.tabs as tab, index (index)}
			<button
				type="button"
				role="tab"
				id="{id}-tab-{index}"
				aria-selected={index === active}
				aria-controls="{id}-panel"
				class={[
					'-mb-px border-b-2 px-3 py-1.5 text-sm',
					index === active
						? 'border-primary font-medium text-foreground'
						: 'border-transparent text-muted-foreground hover:text-foreground'
				]}
				onclick={() => (selected = index)}
			>
				{tab.props.label}
			</button>
		{/each}
	</div>
	{#if props.tabs[active]}
		<div
			role="tabpanel"
			id="{id}-panel"
			aria-labelledby="{id}-tab-{active}"
			class="flex flex-col gap-3 pt-3"
		>
			{@render renderNode(props.tabs[active].props.children)}
		</div>
	{/if}
</div>
