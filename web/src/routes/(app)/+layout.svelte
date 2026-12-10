<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import { api, getConnection } from '#lib/api/client.ts';
	import AppShell from '#lib/components/shell/app-shell.svelte';
	import { createSignalRConnection, useHub } from '#lib/realtime/hub.svelte.ts';
	import type { LayoutProps } from './$types';

	let { children }: LayoutProps = $props();

	const hub = useHub(() => {
		const connection = getConnection();
		return createSignalRConnection(connection.baseUrl, () => connection.token);
	});

	onMount(() => {
		void hub.start();
		return () => void hub.stop();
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
