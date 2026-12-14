<script lang="ts">
	import './layout.css';
	import { ModeWatcher } from 'mode-watcher';
	import { Toaster } from 'svelte-sonner';
	import { QueryClientProvider } from '@tanstack/svelte-query';
	import favicon from '#lib/assets/favicon.svg';
	import { createQueryClient } from '#lib/api/query.ts';
	import type { LayoutProps } from './$types';

	let { children }: LayoutProps = $props();
	const queryClient = createQueryClient();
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
