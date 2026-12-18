// Intents of home designs (spec 26 §6.6): what blocks, template links and script blocks may ask the host for.
// `navigate` takes a route name, never a raw path; `compose` only prefills the composer, the user sends.

export const routeNames = [
	'home',
	'agent',
	'agent.chat',
	'agent.computer',
	'agent.profile',
	'thread',
	'artifact',
	'inbox',
	'library',
	'jobs',
	'job',
	'knowledge',
	'knowledgeBase',
	'settings'
] as const;
export type RouteName = (typeof routeNames)[number];

const idPattern = /^[0-9a-fA-F-]{36}$/;
const segment = (value: unknown): string | null =>
	typeof value === 'string' && idPattern.test(value) ? value : null;

/**
 * The path of a named route with its IDs (`agent`: the agent's ID, `id`: the thread, artifact, job or knowledge base),
 * or null when a needed ID is missing or not an ID.
 */
export function routeFor(to: string, args: { agent?: unknown; id?: unknown } = {}): string | null {
	const agent = segment(args.agent);
	const id = segment(args.id);
	switch (to) {
		case 'home':
			return '/';
		case 'agent':
			return agent && `/agents/${agent}`;
		case 'agent.chat':
			return agent && `/agents/${agent}/threads/new`;
		case 'agent.computer':
			return agent && `/agents/${agent}/computer`;
		case 'agent.profile':
			return agent && `/agents/${agent}/profile`;
		case 'thread':
			return agent && id && `/agents/${agent}/threads/${id}`;
		case 'artifact':
			return id && `/artifacts/${id}`;
		case 'inbox':
			return '/inbox';
		case 'library':
			return '/library';
		case 'jobs':
			return '/jobs';
		case 'job':
			return id && `/jobs/${id}`;
		case 'knowledge':
			return '/knowledge';
		case 'knowledgeBase':
			return id && `/knowledge/${id}`;
		case 'settings':
			return '/settings';
		default:
			return null;
	}
}

/** Finds an agent by `@slug` or ID. */
export function findAgent<T extends { id: string; slug: string }>(
	agents: readonly T[] | null | undefined,
	ref: unknown
): T | undefined {
	if (typeof ref !== 'string' || !agents) return undefined;
	return ref.startsWith('@')
		? agents.find((agent) => agent.slug === ref.slice(1))
		: agents.find((agent) => agent.id === ref);
}

// ── compose ─────────────────────────────────────────────────────────────────────────────────────

export const maxComposeText = 4000;

let draft: { agentId: string; text: string } | null = null;

/** Leaves text for the next new-thread composer of `agentId` (the `compose` intent). */
export function setComposeDraft(agentId: string, text: string): void {
	draft = { agentId, text: text.slice(0, maxComposeText) };
}

/** The draft for `agentId`, once. */
export function takeComposeDraft(agentId: string): string | null {
	if (!draft || draft.agentId !== agentId) return null;
	const text = draft.text;
	draft = null;
	return text;
}
