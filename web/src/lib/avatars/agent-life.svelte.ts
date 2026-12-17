import { SvelteMap } from 'svelte/reactivity';
import type { HubEvent } from '#lib/realtime/hub.svelte.ts';
import type { ArtifactEvent } from '#lib/api/artifacts.ts';
import {
	expressionFor,
	reactionsFor,
	type AgentExpression,
	transitionsFor,
	type AgentStatusName,
	type AvatarReaction,
	type StatusSnapshot
} from './expression.ts';

// The live state behind every avatar (spec 23 §6.2): the latest `agent.status` of each agent and the one-shot
// reactions its avatars play. Reactions come from real transitions and events only, each once: a state first seen,
// or first seen after a resync, is a baseline, and an event that arrives twice (workspace and thread topic) plays once.

export interface AgentStatusData {
	agentId: string;
	status: AgentStatusName;
	activeRunCount: number;
	pendingInputCount: number;
	currentActivity: string | null;
	lastErrorCode?: string | null;
	delegatingToAgentIds?: string[];
}

/** The latest reactions of an agent; `id` grows with every new batch, so avatars play each batch once. */
export interface ReactionBatch {
	id: number;
	items: AvatarReaction[];
}

type Hub = {
	on<T>(type: string, handler: (event: HubEvent<T>) => void): () => void;
	onResynced(handler: () => void): () => void;
};

const seenLimit = 500;

/** What the API lists about an agent; live `agent.status` data is laid over it. */
export interface AgentFaceSource {
	id: string;
	status: AgentStatusName;
	currentActivity?: string | null;
	lastErrorCode?: string | null;
	archivedAt?: string | null;
}

export interface ExpressionContext {
	/** Text of the agent's run streams in the open chat. */
	streaming?: boolean;
	/** The avatar element of a delegate on screen, if any; without it a delegating agent looks at nothing. */
	findDelegate?: (agentIds: string[]) => Element | null;
}

export class AgentLife {
	readonly status = new SvelteMap<string, AgentStatusData>();
	readonly reactions = new SvelteMap<string, ReactionBatch>();
	/* eslint-disable svelte/prefer-svelte-reactivity -- bookkeeping only; nothing renders these */
	readonly #previous = new Map<string, StatusSnapshot>();
	readonly #seen = new Set<string>();
	/* eslint-enable svelte/prefer-svelte-reactivity */
	#batch = 0;

	/** Follows the hub's events; returns the cleanup. */
	start(hub: Hub): () => void {
		const offs = [
			hub.on<AgentStatusData>('agent.status', (event) => this.applyStatus(event.data)),
			hub.on<ArtifactEvent>('artifact.published', (event) => {
				const key = `artifact:${event.data.artifactId}:${event.data.versionId ?? event.id}`;
				if (this.#once(key)) this.#play(event.data.agentId, reactionsFor('artifactPublished'));
			}),
			hub.onResynced(() => this.resynced())
		];
		return () => {
			for (const off of offs) off();
		};
	}

	/** An `agent.status`: stored, and a real transition plays its reactions. */
	applyStatus(data: AgentStatusData): void {
		const previous = this.#previous.get(data.agentId) ?? null;
		const next: StatusSnapshot = { status: data.status, lastErrorCode: data.lastErrorCode ?? null };
		this.#previous.set(data.agentId, next);
		this.status.set(data.agentId, data);
		const items = transitionsFor(previous, next);
		if (items.length > 0) this.#play(data.agentId, items);
	}

	/** States listed by the API are baselines: they never react, but later events compare with them. */
	baseline(agents: { id: string; status: AgentStatusName; lastErrorCode?: string | null }[]): void {
		for (const agent of agents) {
			if (!this.#previous.has(agent.id)) {
				this.#previous.set(agent.id, {
					status: agent.status,
					lastErrorCode: agent.lastErrorCode ?? null
				});
			}
		}
	}

	/** The expression of an agent: its listed state with the latest `agent.status` over it (spec 23 §6.2). */
	expressionOf(agent: AgentFaceSource, context: ExpressionContext = {}): AgentExpression {
		const live = this.status.get(agent.id);
		// A listed state is the baseline the next agent.status compares with.
		this.baseline([agent]);
		const delegates = live?.delegatingToAgentIds ?? [];
		return expressionFor({
			status: live?.status ?? agent.status,
			currentActivity: live ? live.currentActivity : agent.currentActivity,
			lastErrorCode: live ? live.lastErrorCode : agent.lastErrorCode,
			streaming: context.streaming,
			delegatingTo: delegates.length > 0 ? (context.findDelegate?.(delegates) ?? true) : null,
			archived: !!agent.archivedAt
		});
	}

	/** The user sent the agent a message: it nods. */
	messageSent(agentId: string): void {
		this.#play(agentId, reactionsFor('messageSent'));
	}

	/** Events may have been missed: the next state of each agent is a baseline, not a transition. */
	resynced(): void {
		this.#previous.clear();
	}

	#once(key: string): boolean {
		if (this.#seen.has(key)) return false;
		this.#seen.add(key);
		if (this.#seen.size > seenLimit) this.#seen.delete(this.#seen.values().next().value!);
		return true;
	}

	#play(agentId: string, items: AvatarReaction[]): void {
		this.reactions.set(agentId, { id: ++this.#batch, items });
	}
}

export const agentLife = new AgentLife();
