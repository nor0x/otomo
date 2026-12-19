import { getContext, setContext } from 'svelte';
import { getHomeData as fetchHomeData, type HomeData, type HomeScope } from '#lib/api/home.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';

// The live home data (spec 26 §5.3): blocks say which scopes they read, the client loads only those with
// `GET /api/home/data?scopes=` and keeps them live from the events that already exist. `agent.status` is applied in
// place; other events refetch the scopes they touch, each at most every 2 seconds. `now` ticks every minute.

export const refetchInterval = 2000;

/** Which scopes an event touches. */
export const eventScopes: Readonly<Record<string, readonly HomeScope[]>> = {
	'agent.updated': ['agents', 'knowledge', 'prompts'],
	'run.status': ['agents', 'threads', 'delegations', 'usage'],
	'sandbox.status': ['agents'],
	'inputRequest.created': ['inbox', 'agents', 'threads'],
	'inputRequest.resolved': ['inbox', 'agents', 'threads'],
	'job.run': ['jobs'],
	'artifact.published': ['artifacts'],
	'artifact.updated': ['artifacts'],
	'artifact.deleted': ['artifacts'],
	'knowledge.document': ['knowledge'],
	'thread.updated': ['threads']
};

export interface AgentStatusEvent {
	agentId: string;
	status: NonNullable<HomeData['agents']>[number]['status'];
	activeRunCount: number;
	pendingInputCount: number;
	currentActivity: string | null;
}

/** The room's grouping (spec 23 `groupOf`), as the server computes it for home data. */
export function groupOf(
	status: AgentStatusEvent['status'],
	pending: number,
	activeRuns: number
): string {
	if (pending > 0 || status === 'WaitingForInput') return 'needsYou';
	if (status === 'Disabled') return 'resting';
	if (status === 'Error') return 'needsYou';
	return status === 'Running' || activeRuns > 0 ? 'working' : 'around';
}

/** The current time as ISO text (a plain value, not reactive state). */
const isoNow = (): string => new Date().toISOString();

const empty = (): HomeData => ({
	user: null,
	workspace: null,
	now: null,
	agents: null,
	inbox: null,
	threads: null,
	delegations: null,
	jobs: null,
	artifacts: null,
	knowledge: null,
	prompts: null,
	usage: null
});

type Hub = Pick<RealtimeHub, 'on' | 'onResynced'>;

/** Loads home data for some scopes (the others null). */
export type HomeDataFetcher = (scopes: readonly HomeScope[]) => Promise<HomeData>;

export class HomeDataClient {
	data = $state<HomeData>(empty());
	/** Scopes whose first load failed, with the message; blocks show it. */
	errors = $state<Partial<Record<HomeScope, string>>>({});

	readonly #fetch: HomeDataFetcher;
	// Bookkeeping, not rendered.
	// eslint-disable-next-line svelte/prefer-svelte-reactivity
	readonly #used = new Map<HomeScope, number>();
	// eslint-disable-next-line svelte/prefer-svelte-reactivity
	readonly #dirty = new Set<HomeScope>();
	readonly #offs: (() => void)[];
	#timer: ReturnType<typeof setTimeout> | null = null;
	#clock: ReturnType<typeof setInterval> | null = null;
	#lastFetch = 0;

	constructor(hub: Hub, fetcher: HomeDataFetcher = fetchHomeData) {
		this.#fetch = fetcher;
		this.#offs = [
			hub.on<AgentStatusEvent>('agent.status', (event) => this.#applyStatus(event.data)),
			...Object.entries(eventScopes).map(([type, scopes]) =>
				hub.on(type, () => this.#mark(scopes))
			),
			hub.onResynced(() => this.#mark([...this.#used.keys()]))
		];
	}

	/** Registers the scopes a block reads and loads the new ones; returns the release. */
	use(scopes: readonly HomeScope[]): () => void {
		const fresh = scopes.filter((scope) => !this.#used.has(scope));
		for (const scope of scopes) this.#used.set(scope, (this.#used.get(scope) ?? 0) + 1);
		if (fresh.length) void this.#load(fresh);
		if (scopes.includes('now') && !this.#clock) {
			this.#clock = setInterval(() => (this.data.now = isoNow()), 60_000);
		}
		let released = false;
		return () => {
			if (released) return;
			released = true;
			for (const scope of scopes) {
				const count = (this.#used.get(scope) ?? 1) - 1;
				if (count > 0) this.#used.set(scope, count);
				else this.#used.delete(scope);
			}
			if (!this.#used.has('now') && this.#clock) {
				clearInterval(this.#clock);
				this.#clock = null;
			}
		};
	}

	/** Loads every scope in use again (the editor switching between sample and live data). */
	refresh(): Promise<void> {
		const scopes = [...this.#used.keys()];
		return scopes.length ? this.#load(scopes) : Promise.resolve();
	}

	dispose(): void {
		this.#offs.forEach((off) => off());
		if (this.#timer) clearTimeout(this.#timer);
		if (this.#clock) clearInterval(this.#clock);
	}

	async #load(scopes: readonly HomeScope[]): Promise<void> {
		this.#lastFetch = Date.now();
		try {
			const result = await this.#fetch(scopes);
			const data = this.data as Record<HomeScope, unknown>;
			for (const scope of scopes) {
				data[scope] = result[scope];
				delete this.errors[scope];
			}
		} catch (error) {
			for (const scope of scopes) {
				if (this.data[scope] === null) {
					this.errors[scope] = error instanceof Error ? error.message : String(error);
				}
			}
		}
	}

	#mark(scopes: readonly HomeScope[]): void {
		for (const scope of scopes) if (this.#used.has(scope)) this.#dirty.add(scope);
		if (!this.#dirty.size || this.#timer) return;
		const wait = Math.max(0, this.#lastFetch + refetchInterval - Date.now());
		this.#timer = setTimeout(() => {
			this.#timer = null;
			const scopes = [...this.#dirty];
			this.#dirty.clear();
			if (scopes.length) void this.#load(scopes);
		}, wait);
	}

	#applyStatus(event: AgentStatusEvent): void {
		const agent = this.data.agents?.find((a) => a.id === event.agentId);
		if (!agent) return;
		agent.status = event.status;
		agent.pending = event.pendingInputCount;
		agent.activity = event.currentActivity;
		agent.group = groupOf(event.status, event.pendingInputCount, event.activeRunCount);
	}
}

const key = Symbol('home-data');

export function setHomeData(client: HomeDataClient): HomeDataClient {
	return setContext(key, client);
}

export function homeDataContext(): HomeDataClient {
	const client = getContext<HomeDataClient | undefined>(key);
	if (!client) throw new Error('Home blocks need the home page’s HomeDataClient.');
	return client;
}

/** Registers a block's scopes for as long as it is mounted. Call while the component initializes. */
export function useHomeData(scopes: readonly HomeScope[]): HomeDataClient {
	const client = homeDataContext();
	$effect(() => client.use(scopes));
	return client;
}
