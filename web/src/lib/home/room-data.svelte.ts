import { getContext, setContext } from 'svelte';
import { createQuery, type QueryClient } from '@tanstack/svelte-query';
import { inputQueryKeys, listInputRequests } from '#lib/api/inputs.ts';
import { getWorkspaceStatus, workspaceQueryKeys } from '#lib/api/workspace.ts';
import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
import { LiveAgentStatus } from '#lib/components/overview/live-agents.svelte.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';
import { layout, railOrder } from '#lib/state/layout.svelte.ts';

/**
 * What the `room` and `board` blocks show (spec 23 §7.2, spec 20 §4.1): one call to the workspace status, kept live by
 * `agent.status` (merged in place) and refetched on run, sandbox, agent, input and job changes, plus the pending input
 * requests for "Needs you". The home page makes one for all its blocks. Create it while a component initializes.
 */
export class RoomData {
	readonly #queryClient: QueryClient;
	readonly #live: LiveAgentStatus;
	readonly #offs: (() => void)[];

	readonly status = createQuery(() => ({
		queryKey: workspaceQueryKeys.status,
		queryFn: getWorkspaceStatus,
		placeholderData: (previous) => previous
	}));

	readonly pendingRequests = createQuery(() => ({
		queryKey: inputQueryKeys.list('Pending'),
		queryFn: () => listInputRequests({ status: 'Pending', limit: 100 }),
		placeholderData: (previous) => previous
	}));

	readonly agents = $derived.by(() => this.#live.merge(this.status.data?.agents ?? []));
	readonly roomAgents = $derived.by(() =>
		railOrder(
			this.agents.filter((agent) => !agent.archivedAt),
			layout.railAgentIds
		)
	);
	readonly runs = $derived(this.status.data?.runningRuns ?? []);
	readonly requests = $derived(this.pendingRequests.data?.items ?? []);

	/** The room's Arrange mode: room options shown, and the board in edit mode. */
	arranging = $state(false);
	/** The board block registers itself so that Arrange can start its editing. */
	board: { edit: () => void } | undefined = undefined;

	constructor(hub: RealtimeHub, queryClient: QueryClient) {
		this.#queryClient = queryClient;
		this.#live = new LiveAgentStatus(hub);
		refreshAgentsOnEvents(queryClient);
		const refetch = () => this.refetch();
		this.#offs = [
			...[
				'run.status',
				'sandbox.status',
				'agent.updated',
				'inputRequest.created',
				'inputRequest.resolved',
				'job.run'
			].map((type) => hub.on(type, refetch)),
			hub.onResynced(() => {
				this.#live.updates = {};
				refetch();
			})
		];
	}

	refetch(): void {
		void this.#queryClient.invalidateQueries({ queryKey: workspaceQueryKeys.status });
		void this.#queryClient.invalidateQueries({ queryKey: inputQueryKeys.list('Pending') });
	}

	toggleArrange(): void {
		this.arranging = !this.arranging;
		if (this.arranging && layout.room.board) this.board?.edit();
	}

	dispose(): void {
		this.#live.dispose();
		this.#offs.forEach((off) => off());
	}
}

const key = Symbol('room-data');

export function setRoomData(data: RoomData): RoomData {
	return setContext(key, data);
}

export function getRoomData(): RoomData {
	const data = getContext<RoomData | undefined>(key);
	if (!data) throw new Error('The room blocks need the home page’s RoomData.');
	return data;
}
