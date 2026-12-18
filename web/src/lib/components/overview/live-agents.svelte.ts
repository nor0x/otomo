import type { AgentSummary } from '#lib/api/agents.ts';
import type { Schemas } from '#lib/api/client.ts';
import type { ThreadHub } from '#lib/state/thread.svelte.ts';

/** An agent with its live state from `agent.status` events (spec 03 §5.7). */
export type LiveAgent = AgentSummary & { currentActivity: string | null };

export interface AgentStatusData {
	agentId: string;
	status: Schemas['AgentStatus'];
	activeRunCount: number;
	pendingInputCount: number;
	currentActivity: string | null;
}

/** Keeps the latest `agent.status` of every agent; `merge` lays it over the listed agents. */
export class LiveAgentStatus {
	updates = $state<Record<string, AgentStatusData>>({});
	readonly #off: () => void;

	constructor(hub: Pick<ThreadHub, 'on'>) {
		this.#off = hub.on<AgentStatusData>('agent.status', (event) => {
			this.updates[event.data.agentId] = event.data;
		});
	}

	merge(agents: AgentSummary[]): LiveAgent[] {
		return agents.map((agent) => {
			const live = this.updates[agent.id];
			return live
				? {
						...agent,
						status: live.status,
						activeRunCount: live.activeRunCount,
						pendingInputCount: live.pendingInputCount,
						currentActivity: live.currentActivity
					}
				: { ...agent, currentActivity: agent.currentActivity ?? null };
		});
	}

	dispose(): void {
		this.#off();
	}
}
