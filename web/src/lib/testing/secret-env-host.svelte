<script lang="ts">
	import { QueryClient, QueryClientProvider } from '@tanstack/svelte-query';
	import type { ConfigIssue } from '#lib/api/agents.ts';
	import SecretEnvEditor from '#lib/components/agents/secret-env-editor.svelte';

	// Component tests only: the secret variable editor with its bound map shown as JSON.

	let {
		initial = {},
		templateNames = [],
		errors = [],
		reset = null
	}: {
		initial?: Record<string, string>;
		templateNames?: string[];
		errors?: ConfigIssue[];
		/** Replaces the map from outside, like Discard changes. */
		reset?: Record<string, string> | null;
	} = $props();

	const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
	// svelte-ignore state_referenced_locally
	let map = $state<Record<string, string>>({ ...initial });
</script>

<QueryClientProvider {client}>
	<SecretEnvEditor bind:secretEnv={map} {templateNames} {errors} />
	<pre data-testid="secret-env-map">{JSON.stringify(map)}</pre>
	{#if reset}
		<button type="button" data-testid="secret-env-reset" onclick={() => (map = { ...reset })}>
			reset
		</button>
	{/if}
</QueryClientProvider>
