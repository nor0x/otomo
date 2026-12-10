<script lang="ts">
	import './layout.css';
	import { onMount } from 'svelte';
	import { ModeWatcher } from 'mode-watcher';
	import { Toaster } from 'svelte-sonner';
	import { QueryClientProvider } from '@tanstack/svelte-query';
	import favicon from '#lib/assets/favicon.svg';
	import { createQueryClient } from '#lib/api/query.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import type { LayoutProps } from './$types';

	let { children }: LayoutProps = $props();
	const queryClient = createQueryClient();

	onMount(() => preferences.load());
</script>

<svelte:head>
	<link rel="icon" href={favicon} />
	<title>otomo</title>
</svelte:head>

<ModeWatcher />
<Toaster richColors closeButton position="top-right" />
<QueryClientProvider client={queryClient}>
	{@render children()}
</QueryClientProvider>
