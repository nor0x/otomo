<script lang="ts">
	// Test host for home-template.svelte: the contexts of the home page with fixed home data the test can change.
	import { QueryClient, setQueryClientContext } from '@tanstack/svelte-query';
	import { onDestroy } from 'svelte';
	import { inputQueryKeys } from '#lib/api/inputs.ts';
	import { workspaceQueryKeys } from '#lib/api/workspace.ts';
	import { setDesignContext } from '#lib/home/block-context.ts';
	import { HomeDataClient, setHomeData } from '#lib/home/data.svelte.ts';
	import { RoomData, setRoomData } from '#lib/home/room-data.svelte.ts';
	import type { TemplateAllowList } from '#lib/home/sanitize.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import allowList from '../../../../../../src/Otomo.Server/Home/Catalog/template-allowlist.json';
	import HomeTemplate from '../home-template.svelte';
	import { homeData, silentConnection, workspaceStatus } from './fixtures.ts';

	let {
		source,
		options = {},
		onready
	}: {
		source: string;
		options?: Record<string, unknown>;
		onready?: (home: HomeDataClient) => void;
	} = $props();

	const client = new QueryClient({
		defaultOptions: { queries: { retry: false, staleTime: Infinity } }
	});
	client.setQueryData(workspaceQueryKeys.status, workspaceStatus());
	client.setQueryData(inputQueryKeys.list('Pending'), { items: [], nextCursor: null });
	setQueryClientContext(client);
	const hub = useHub(silentConnection);
	const room = setRoomData(new RoomData(hub, client));
	const data = homeData();
	const home = setHomeData(new HomeDataClient(hub, () => Promise.resolve(data)));
	setDesignContext({ assets: {} });
	// svelte-ignore state_referenced_locally
	onready?.(home);
	onDestroy(() => {
		room.dispose();
		home.dispose();
	});

	let error = $state('');
	let external = $state('');
</script>

<HomeTemplate
	{source}
	{options}
	allowList={allowList as unknown as TemplateAllowList}
	onerror={(reason: string) => (error = reason)}
	onexternal={(url: string) => (external = url)}
/>
<output data-testid="template-error">{error}</output>
<output data-testid="template-external">{external}</output>
