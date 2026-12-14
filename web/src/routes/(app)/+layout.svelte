<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import { api, getConnection } from '#lib/api/client.ts';
	import AppShell from '#lib/components/shell/app-shell.svelte';
	import { getBridge } from '#lib/native/index.ts';
	import { createSignalRConnection, useHub } from '#lib/realtime/hub.svelte.ts';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import type { LayoutProps } from './$types';

	let { children }: LayoutProps = $props();

	const hub = useHub(() => {
		const connection = getConnection();
		return createSignalRConnection(connection.baseUrl, () => connection.token);
	});

	onMount(() => {
		void hub.start();
		const stopInbox = inbox.start(hub);
		// Appearance, chat and layout preferences live on the server and follow other clients' changes (spec 20).
		const stopPreferences = preferences.start(hub);
		const stopLayout = layout.start(hub);
		return () => {
			stopInbox();
			stopPreferences();
			stopLayout();
			void hub.stop();
		};
	});

	$effect(() => preferences.apply());

	// The app icon badge shows the pending approvals and questions (spec 19 §5.6).
	$effect(() => {
		getBridge()
			.setBadgeCount(inbox.pending)
			.catch(() => {});
	});

	async function signOut() {
		await api.POST('/api/auth/logout');
		await hub.stop();
		await goto('/login', { invalidateAll: true });
	}
</script>

<AppShell status={hub.status} onsignout={signOut}>
	{@render children()}
</AppShell>
