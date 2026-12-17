import type { InputRequest } from '#lib/api/inputs.ts';
import type { AgentStatusName } from '#lib/avatars/expression.ts';

// The room's groups (spec 23 §7.2): what each agent needs from the user decides where it stands.

export type RoomGroup = 'needs' | 'working' | 'around' | 'resting';

export const roomGroups: RoomGroup[] = ['needs', 'working', 'around', 'resting'];

export interface RoomAgentState {
	id: string;
	enabled: boolean;
	status: AgentStatusName;
	activeRunCount: number;
	pendingInputCount: number;
}

/**
 * Needs you: pending input requests or an error. Resting: disabled. Working: running. Around: the others. A disabled
 * agent with a pending request still needs the user.
 */
export function groupOf(agent: RoomAgentState): RoomGroup {
	if (agent.pendingInputCount > 0 || agent.status === 'WaitingForInput') return 'needs';
	if (!agent.enabled || agent.status === 'Disabled') return 'resting';
	if (agent.status === 'Error') return 'needs';
	if (agent.status === 'Running' || agent.activeRunCount > 0) return 'working';
	return 'around';
}

/** The agents of each group, each in the given (rail) order. */
export function groupAgents<T extends RoomAgentState>(
	agents: readonly T[]
): Record<RoomGroup, T[]> {
	const groups: Record<RoomGroup, T[]> = { needs: [], working: [], around: [], resting: [] };
	for (const agent of agents) groups[groupOf(agent)].push(agent);
	return groups;
}

/** Each agent's pending input requests, oldest first. */
export function pendingByAgent(requests: readonly InputRequest[]): Map<string, InputRequest[]> {
	const byAgent = new Map<string, InputRequest[]>();
	const sorted = [...requests].sort((a, b) => a.createdAt.localeCompare(b.createdAt));
	for (const request of sorted) {
		if (request.status !== 'Pending') continue;
		byAgent.set(request.agentId, [...(byAgent.get(request.agentId) ?? []), request]);
	}
	return byAgent;
}

/**
 * Who delegates to whom, from the running runs: the agent of a running child run, under the agent of its running
 * parent run. Used until `agent.status` brings `delegatingToAgentIds`.
 */
export function delegationsFromRuns(
	runs: readonly { id: string; agentId: string; parentRunId?: string | null }[]
): Map<string, string[]> {
	const agentOfRun = new Map(runs.map((run) => [run.id, run.agentId]));
	const delegates = new Map<string, string[]>();
	for (const run of runs) {
		const parentAgent = run.parentRunId ? agentOfRun.get(run.parentRunId) : undefined;
		if (!parentAgent || parentAgent === run.agentId) continue;
		const list = delegates.get(parentAgent) ?? [];
		if (!list.includes(run.agentId)) delegates.set(parentAgent, [...list, run.agentId]);
	}
	return delegates;
}

/** Elapsed time as `m:ss` (or `h:mm:ss`). */
export function elapsed(fromIso: string, now: number): string {
	const total = Math.max(0, Math.floor((now - Date.parse(fromIso)) / 1000));
	const h = Math.floor(total / 3600);
	const m = Math.floor((total % 3600) / 60);
	const s = String(total % 60).padStart(2, '0');
	return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${s}` : `${m}:${s}`;
}

/** The greeting's part of the day, from the local hour. */
export function partOfDay(hour: number): 'morning' | 'afternoon' | 'evening' {
	return hour < 5 ? 'evening' : hour < 12 ? 'morning' : hour < 18 ? 'afternoon' : 'evening';
}
