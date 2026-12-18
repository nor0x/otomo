import type { AgentSummary } from '#lib/api/agents.ts';

// Who uses what (spec 23 §6.8): `GET /api/agents` carries each agent's `uses`, the IDs its current configuration
// refers to. Archived agents are left out.

export type UseKind = 'skill' | 'knowledgeBase' | 'mcpServer' | 'outputType' | 'sandboxTemplate';

export function uses(agent: AgentSummary, kind: UseKind, id: string): boolean {
	const u = agent.uses;
	if (!u) return false;
	switch (kind) {
		case 'skill':
			return u.skillIds.includes(id);
		case 'knowledgeBase':
			return u.knowledgeBaseIds.includes(id);
		case 'mcpServer':
			return u.mcpServerIds.includes(id);
		case 'outputType':
			return u.outputTypeId === id;
		case 'sandboxTemplate':
			return u.sandboxTemplateId === id;
	}
}

/** The agents that use the item, in list order. */
export function usersOf(
	agents: readonly AgentSummary[] | undefined,
	kind: UseKind,
	id: string
): AgentSummary[] {
	return (agents ?? []).filter((a) => !a.archivedAt && uses(a, kind, id));
}

/** The agents that use any item of the kind. */
export function usersOfAny(
	agents: readonly AgentSummary[] | undefined,
	kind: UseKind
): AgentSummary[] {
	return (agents ?? []).filter((a) => {
		const u = a.uses;
		if (a.archivedAt || !u) return false;
		switch (kind) {
			case 'skill':
				return u.skillIds.length > 0;
			case 'knowledgeBase':
				return u.knowledgeBaseIds.length > 0;
			case 'mcpServer':
				return u.mcpServerIds.length > 0;
			case 'outputType':
				return !!u.outputTypeId;
			case 'sandboxTemplate':
				return !!u.sandboxTemplateId;
		}
	});
}
