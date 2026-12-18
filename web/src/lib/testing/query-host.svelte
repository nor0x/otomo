<script lang="ts" generics="Props extends Record<string, unknown>">
	import type { Component } from 'svelte';
	import { QueryClient, QueryClientProvider } from '@tanstack/svelte-query';

	// Component tests only: renders `component` inside a fresh QueryClient.

	let { component: Inner, props }: { component: Component<Props>; props: Props } = $props();

	const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
</script>

<QueryClientProvider {client}>
	<Inner {...props} />
</QueryClientProvider>
