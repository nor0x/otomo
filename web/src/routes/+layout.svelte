<script lang="ts">
	import './layout.css';
	import { ModeWatcher } from 'mode-watcher';
	import { Toaster } from 'svelte-sonner';
	import { QueryClientProvider } from '@tanstack/svelte-query';
	import favicon from '#lib/assets/favicon.svg';
	import { onMount } from 'svelte';
	import { beforeNavigate, goto } from '$app/navigation';
	import { updated } from '$app/state';
	import { createQueryClient } from '#lib/api/query.ts';
	import { getConnection } from '#lib/api/client.ts';
	import { getBridge } from '#lib/native/index.ts';
	import { followDeepLinks } from '#lib/native/native-events.ts';
	import { takeRememberedRoute } from '#lib/native/return-route.ts';
	import { startLocale } from '#lib/i18n/locale.ts';
	import type { LayoutProps } from './$types';

	let { children }: LayoutProps = $props();
	// The language of texts and <html lang> (spec 19 §6.6): English in v1.
	startLocale();
	const queryClient = createQueryClient();

	// A new server build while this tab was open (spec 25 §6.3): the next navigation loads the page anew, so the new
	// build replaces the old one without a click. Browser only: in the native apps the SPA comes with the app.
	beforeNavigate(({ willUnload, to }) => {
		if (updated.current && !willUnload && to?.url && !getBridge().isNative)
			location.href = to.url.href;
	});

	// Native apps: otomo:// links and clicked notifications open their route (spec 21 §6.5, D42); after the app
	// reloaded the SPA for a changed server URL, the route the user was on (spec 21 NA-11).
	onMount(() => {
		const back = getBridge().isNative ? takeRememberedRoute() : null;
		if (back && location.pathname === '/') void goto(back);
		return followDeepLinks(
			getBridge(),
			(route) => void goto(route),
			() => getConnection().baseUrl !== ''
		);
	});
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
