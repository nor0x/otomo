import { onDestroy } from 'svelte';
import type { QueryClient } from '@tanstack/svelte-query';
import { useHub } from '#lib/realtime/hub.svelte.ts';

/** Refreshes agent queries when the server reports a change (`agent.updated`, spec 03). Call during component init. */
export function refreshAgentsOnEvents(queryClient: QueryClient): void {
	let hub;
	try {
		hub = useHub();
	} catch {
		return; // no hub outside the app shell (tests)
	}
	const off = hub.on<{ agentId: string }>('agent.updated', (event) => {
		void queryClient.invalidateQueries({ queryKey: ['agents'] });
		void queryClient.invalidateQueries({ queryKey: ['agent', event.data.agentId] });
	});
	onDestroy(off);
}
