<script lang="ts">
	import Badge from '#lib/components/ui/badge.svelte';
	import { capabilities, type ModelInfo } from '#lib/api/providers.ts';
	import { t } from '#lib/i18n/t.ts';
	import { capabilityLabel } from './provider-ui.ts';

	let { model }: { model: ModelInfo } = $props();
</script>

<span class="inline-flex flex-wrap gap-1">
	{#each capabilities(model) as capability (capability)}
		<Badge class="bg-muted px-2 font-normal text-muted-foreground">
			{t(capabilityLabel(capability))}
		</Badge>
	{/each}
</span>
