import { getContext, setContext } from 'svelte';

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

let draft: { agentId: string; threadId: string | null; text: string } | null = null;

/**
 * Leaves text for the next composer of `agentId`: its new-thread composer (the `compose` intent), or with `threadId`
 * that thread's composer (an artifact UI's `@ToAssistant` in a home widget, spec 27 §6.3).
 */
export function setComposeDraft(
	agentId: string,
	text: string,
	threadId: string | null = null
): void {
	draft = { agentId, threadId, text: text.slice(0, maxComposeText) };
}

/** The draft for `agentId` and `threadId` (null: a new thread), once. */
export function takeComposeDraft(agentId: string, threadId: string | null = null): string | null {
	if (!draft || draft.agentId !== agentId || draft.threadId !== threadId) return null;
	const text = draft.text;
	draft = null;
	return text;
}

// ── running intents ─────────────────────────────────────────────────────────────────────────────

export const intentNames = ['navigate', 'compose', 'openUrl', 'copy', 'notify'] as const;
export type IntentName = (typeof intentNames)[number];

/** What the host does for intents; the page gives it (dialogs and toasts live outside the surface). */
export interface IntentHost {
	agents(): readonly { id: string; slug: string }[];
	goto(path: string): void;
	/** Shows the "Open link?" dialog. */
	openUrl(url: string): void;
	/** Shows a toast with "Copy"; the user's click copies. */
	copy(text: string): void;
	/** Shows a toast labelled with the block's title. */
	notify(text: string): void;
}

/** An intent the host refuses, with a code the block receives. */
export class IntentError extends Error {
	constructor(
		readonly code: string,
		message: string
	) {
		super(message);
	}
}

const textArg = (args: Record<string, unknown>, name: string, max: number): string => {
	const value = args[name];
	if (typeof value !== 'string' || !value)
		throw new IntentError('invalid_args', `'${name}' must be text.`);
	if (value.length > max)
		throw new IntentError('invalid_args', `'${name}' is longer than ${max} characters.`);
	return value;
};

/**
 * Runs an intent of spec 26 §6.6. Nothing here sends a message, answers an approval, starts a job or changes data:
 * `navigate` goes to a named route, `compose` only fills in the composer, the others ask the user first.
 */
export function runIntent(name: string, args: unknown, host: IntentHost): void {
	const a = (args !== null && typeof args === 'object' ? args : {}) as Record<string, unknown>;
	switch (name) {
		case 'navigate': {
			const agent = findAgent(host.agents(), a.agent)?.id ?? a.agent;
			const path = routeFor(typeof a.to === 'string' ? a.to : '', { agent, id: a.id });
			if (!path)
				throw new IntentError('invalid_route', 'There is no such route, or an ID is missing.');
			host.goto(path);
			return;
		}
		case 'compose': {
			const text = textArg(a, 'text', maxComposeText);
			const agents = host.agents();
			const agent = a.agent === undefined ? agents[0] : findAgent(agents, a.agent);
			if (!agent) throw new IntentError('agent_not_found', 'There is no such agent.');
			setComposeDraft(agent.id, text);
			host.goto(routeFor('agent.chat', { agent: agent.id })!);
			return;
		}
		case 'openUrl': {
			const url = textArg(a, 'url', 2048);
			if (!URL.canParse(url) || new URL(url).protocol !== 'https:')
				throw new IntentError('invalid_args', 'Only https: URLs open.');
			host.openUrl(url);
			return;
		}
		case 'copy':
			host.copy(textArg(a, 'text', 10_000));
			return;
		case 'notify':
			host.notify(textArg(a, 'text', 200));
			return;
		default:
			throw new IntentError('unknown_intent', `There is no intent '${name}'.`);
	}
}

const intentHostKey = Symbol('home-intents');

/** The page's intent host for blocks. */
export function setIntentHost(host: IntentHost): void {
	setContext(intentHostKey, host);
}

export function intentHost(): IntentHost | undefined {
	return getContext<IntentHost | undefined>(intentHostKey);
}
