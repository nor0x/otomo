import { createQuery } from '@tanstack/svelte-query';
import { listAgents, queryKeys, type AgentSummary } from '#lib/api/agents.ts';
import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
import { layout, railOrder } from '#lib/state/layout.svelte.ts';

// The rail's agents (spec 23 §7.1), shared by the rail, the phone's agent switcher and the command palette: every
// agent that is not archived, in the user's order, with the live `agent.status` laid over the listed values.

export interface RailAgent {
	agent: AgentSummary;
	pending: number;
	activity: string | null;
}

/** Call during component init. The query is shared (same key) with the other agent lists. */
export function useRailAgents(): { readonly list: RailAgent[]; readonly loaded: boolean } {
	const query = createQuery(() => ({ queryKey: queryKeys.agents(), queryFn: () => listAgents() }));
	const list = $derived(
		railOrder(
			(query.data ?? []).filter((agent) => !agent.archivedAt),
			layout.railAgentIds
		).map((agent) => {
			const live = agentLife.status.get(agent.id);
			return {
				agent,
				pending: live ? live.pendingInputCount : agent.pendingInputCount,
				activity: live ? live.currentActivity : (agent.currentActivity ?? null)
			};
		})
	);
	return {
		get list() {
			return list;
		},
		get loaded() {
			return query.isSuccess;
		}
	};
}
