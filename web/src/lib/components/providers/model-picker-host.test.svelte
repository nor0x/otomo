<script lang="ts">
	// Test host for model-picker.svelte.spec.ts: supplies a QueryClient and shows the bound value.
	import { QueryClient, QueryClientProvider } from '@tanstack/svelte-query';
	import type {
		ModelCapability,
		ModelInfo,
		ModelRef,
		ProviderConnection
	} from '#lib/api/providers.ts';
	import ModelPicker from './model-picker.svelte';

	let {
		models,
		connections,
		capability,
		value = null
	}: {
		models: ModelInfo[];
		connections: ProviderConnection[];
		capability?: ModelCapability;
		value?: ModelRef | null;
	} = $props();

	const client = new QueryClient();
</script>

<QueryClientProvider {client}>
	<ModelPicker bind:value {models} {connections} {capability} />
	<output data-testid="picked">{value ? `${value.connectionId}/${value.modelId}` : ''}</output>
</QueryClientProvider>
