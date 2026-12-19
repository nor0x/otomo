<script lang="ts">
	// Test host for the home blocks: a query client with the workspace status, the hub, the room data and home data
	// from fixtures, the design's assets and script blocks, and an intent host.
	import { QueryClient, setQueryClientContext } from '@tanstack/svelte-query';
	import { onDestroy } from 'svelte';
	import type { HomeData } from '#lib/api/home.ts';
	import { inputQueryKeys } from '#lib/api/inputs.ts';
	import { workspaceQueryKeys } from '#lib/api/workspace.ts';
	import { setDesignContext, type ScriptBlockInfo } from '#lib/home/block-context.ts';
	import { setIntentHost, type IntentHost } from '#lib/home/intents.ts';
	import { HomeDataClient, setHomeData } from '#lib/home/data.svelte.ts';
	import { parseGridLayout } from '#lib/home/design.ts';
	import { RoomData, setRoomData } from '#lib/home/room-data.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import HomeBlock from '../home-block.svelte';
	import { homeData, silentConnection, workspaceStatus } from './fixtures.ts';

	let {
		type,
		options = {},
		data = homeData(),
		assets = {},
		scriptBlocks = {},
		intents,
		dataDelayMs = 0
	}: {
		type: string;
		options?: Record<string, unknown>;
		data?: HomeData;
		assets?: Record<string, string>;
		scriptBlocks?: Record<string, ScriptBlockInfo>;
		intents?: IntentHost;
		/** How long the home data takes to load. */
		dataDelayMs?: number;
	} = $props();

	const client = new QueryClient({
		defaultOptions: { queries: { retry: false, staleTime: Infinity } }
	});
	client.setQueryData(workspaceQueryKeys.status, workspaceStatus());
	client.setQueryData(inputQueryKeys.list('Pending'), { items: [], nextCursor: null });
	setQueryClientContext(client);
	const hub = useHub(silentConnection);
	const room = setRoomData(new RoomData(hub, client));
	// svelte-ignore state_referenced_locally
	const fixed = data;
	// svelte-ignore state_referenced_locally
	const delay = dataDelayMs;
	const home = setHomeData(
		new HomeDataClient(hub, () => new Promise((resolve) => setTimeout(() => resolve(fixed), delay)))
	);
	setDesignContext({
		ref: 'local/local#test',
		get assets() {
			return assets;
		},
		get scriptBlocks() {
			return scriptBlocks;
		}
	});
	// svelte-ignore state_referenced_locally
	if (intents) setIntentHost(intents);
	onDestroy(() => {
		room.dispose();
		home.dispose();
	});

	const block = $derived(
		parseGridLayout({
			kind: 'grid',
			blocks: [{ id: 'b', type, x: 0, y: 0, w: 12, h: 'auto', options }]
		}).blocks[0]
	);
</script>

<HomeBlock {block} />
