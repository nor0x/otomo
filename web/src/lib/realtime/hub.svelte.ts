import {
	HubConnectionBuilder,
	HttpTransportType,
	LogLevel,
	type IRetryPolicy
} from '@microsoft/signalr';

export type HubStatus = 'connected' | 'reconnecting' | 'offline';

/** Envelope pushed by the server's `event` method (spec 03 §5.7). */
export interface HubEvent<T = unknown> {
	id: string;
	type: string;
	ts: string;
	topic: string;
	data: T;
}

/** The part of a SignalR `HubConnection` the hub uses; tests pass a fake. */
export interface HubConnectionLike {
	start(): Promise<void>;
	stop(): Promise<void>;
	on(method: string, handler: (event: HubEvent) => void): void;
	invoke<T = unknown>(method: string, ...args: unknown[]): Promise<T>;
	onreconnecting(callback: (error?: Error) => void): void;
	onreconnected(callback: (connectionId?: string) => void): void;
	onclose(callback: (error?: Error) => void): void;
}

export interface SubscribeResult {
	accepted: string[];
	rejected: string[];
}

/** 0 s, 1 s, 2 s, 5 s, 10 s, then every 30 s; never gives up. */
export function retryDelay(attempt: number): number {
	const steps = [0, 1_000, 2_000, 5_000, 10_000];
	return steps[attempt] ?? 30_000;
}

type Handler = (event: HubEvent) => void;

/** Hidden at least this long, a connection that says it is up is checked on resume (spec 21 §6.4, D44). */
export const resumeCheckAfterMs = 30_000;
/** How long the check may take before the connection counts as dead. */
export const resumeCheckTimeoutMs = 5_000;

/**
 * Realtime client (spec 19 §5.4): one connection, ref-counted topic subscriptions,
 * handlers by event type, and a `resynced` signal after reconnects so stores can refetch.
 */
export class RealtimeHub {
	status = $state<HubStatus>('offline');

	readonly #create: () => HubConnectionLike;
	/* eslint-disable svelte/prefer-svelte-reactivity -- bookkeeping only; nothing renders these */
	readonly #topics = new Map<string, number>();
	readonly #handlers = new Map<string, Set<Handler>>();
	readonly #resynced = new Set<() => void>();
	/** Topics the server has confirmed on the current connection. */
	readonly #confirmed = new Set<string>();
	readonly #waiting = new Set<{ topics: string[]; call: () => void }>();
	/* eslint-enable svelte/prefer-svelte-reactivity */
	#connection: HubConnectionLike | undefined;
	#presence: string | null = null;
	#visible = true;
	#stopped = true;
	#attempt = 0;
	#retryTimer: ReturnType<typeof setTimeout> | undefined;
	#resuming: Promise<void> | undefined;

	constructor(create: () => HubConnectionLike) {
		this.#create = create;
	}

	/** Connects, retrying with backoff until it works or {@link stop} is called. */
	async start(): Promise<void> {
		if (!this.#stopped) return;
		this.#stopped = false;
		this.#open();
		await this.#tryStart(false);
	}

	async stop(): Promise<void> {
		this.#stopped = true;
		clearTimeout(this.#retryTimer);
		const connection = this.#connection;
		this.#connection = undefined;
		this.status = 'offline';
		this.#confirmed.clear();
		await connection?.stop();
	}

	/**
	 * The page or the app came back after `hiddenMs` (spec 21 §6.4, D44). A connection that is down is replaced at
	 * once instead of waiting for the next retry. One that says it is up is checked after {@link resumeCheckAfterMs}
	 * or more hidden (the OS may have closed its socket without telling it) and replaced when the check fails. A new
	 * connection emits `resynced`, so stores refetch what they missed; a connection that passed the check missed nothing.
	 */
	resume(hiddenMs: number): Promise<void> {
		if (this.#stopped) return Promise.resolve();
		this.#resuming ??= this.#resume(hiddenMs).finally(() => {
			this.#resuming = undefined;
		});
		return this.#resuming;
	}

	/**
	 * Whether the page is visible. A hidden page shows no thread, so the hub tells the server no presence while
	 * hidden (spec 15 §6.5: external notifications are skipped only for a client that shows the thread).
	 */
	setVisible(visible: boolean): void {
		if (this.#visible === visible) return;
		this.#visible = visible;
		if (this.status === 'connected') void this.#sendPresence();
	}

	/**
	 * Subscribes to topics until the returned function is called. Topics are ref-counted.
	 *
	 * The server sends a topic's events only once it has the subscription, which takes a round trip, and after a page
	 * load only once the hub has connected. Data loaded before then may miss a change. `onSubscribed` is called once
	 * when the server has confirmed every topic, unless they were confirmed already: a caller that loaded data
	 * refetches it there. (After a reconnect, `resynced` follows as well.)
	 */
	subscribe(topics: string[], onSubscribed?: () => void): () => void {
		const added = topics.filter((topic) => {
			const count = this.#topics.get(topic) ?? 0;
			this.#topics.set(topic, count + 1);
			return count === 0;
		});
		const waiter = onSubscribed && { topics, call: onSubscribed };
		if (waiter && !topics.every((topic) => this.#confirmed.has(topic))) this.#waiting.add(waiter);
		if (added.length && this.status === 'connected') void this.#subscribeNow(added);

		let done = false;
		return () => {
			if (done) return;
			done = true;
			if (waiter) this.#waiting.delete(waiter);
			const removed = topics.filter((topic) => {
				const count = (this.#topics.get(topic) ?? 1) - 1;
				if (count <= 0) this.#topics.delete(topic);
				else this.#topics.set(topic, count);
				return count <= 0;
			});
			for (const topic of removed) this.#confirmed.delete(topic);
			if (removed.length && this.status === 'connected') void this.#invoke('Unsubscribe', removed);
		};
	}

	/**
	 * Tells the server which thread this client shows (spec 15 §5.2), so it skips external notifications for it.
	 * Sent again after reconnects.
	 */
	setPresence(threadId: string | null): void {
		this.#presence = threadId;
		if (this.status === 'connected') void this.#sendPresence();
	}

	/** Calls `handler` for events of `type` (`*` for all). Returns an unsubscribe function. */
	on<T = unknown>(type: string, handler: (event: HubEvent<T>) => void): () => void {
		let set = this.#handlers.get(type);
		// eslint-disable-next-line svelte/prefer-svelte-reactivity -- not rendered
		if (!set) this.#handlers.set(type, (set = new Set()));
		set.add(handler as Handler);
		return () => set.delete(handler as Handler);
	}

	/** Called after a reconnect, once topics are resubscribed. Events may have been missed. */
	onResynced(handler: () => void): () => void {
		this.#resynced.add(handler);
		return () => this.#resynced.delete(handler);
	}

	get topics(): string[] {
		return [...this.#topics.keys()];
	}

	/** A new connection whose callbacks count only while it is the current one. */
	#open(): HubConnectionLike {
		const connection = this.#create();
		this.#connection = connection;
		const current = () => this.#connection === connection && !this.#stopped;
		connection.on('event', (event) => {
			if (current()) this.#dispatch(event);
		});
		connection.onreconnecting(() => {
			if (!current()) return;
			this.status = 'reconnecting';
			this.#confirmed.clear();
		});
		connection.onreconnected(() => {
			if (current()) void this.#afterReconnect();
		});
		connection.onclose(() => {
			if (!current()) return;
			this.status = 'reconnecting';
			this.#confirmed.clear();
			this.#scheduleStart();
		});
		return connection;
	}

	async #resume(hiddenMs: number): Promise<void> {
		if (this.status === 'connected') {
			if (!(hiddenMs >= resumeCheckAfterMs) || (await this.#isAlive())) return;
		}
		if (this.#stopped) return;
		// Down, reconnecting by itself, or dead: start over with a new connection now.
		clearTimeout(this.#retryTimer);
		const old = this.#connection;
		this.#open();
		this.status = 'reconnecting';
		this.#confirmed.clear();
		this.#attempt = 0;
		void old?.stop().catch(() => {});
		await this.#tryStart(true);
	}

	/** Whether the connection answers a call within {@link resumeCheckTimeoutMs}; the call sends the presence again. */
	async #isAlive(): Promise<boolean> {
		const connection = this.#connection;
		if (!connection) return false;
		let timer: ReturnType<typeof setTimeout> | undefined;
		const timeout = new Promise<false>((resolve) => {
			timer = setTimeout(() => resolve(false), resumeCheckTimeoutMs);
		});
		try {
			return await Promise.race([
				connection.invoke('SetPresence', this.#currentPresence()).then(
					() => true,
					() => false
				),
				timeout
			]);
		} finally {
			clearTimeout(timer);
		}
	}

	#currentPresence(): string | null {
		return this.#visible ? this.#presence : null;
	}

	async #tryStart(isRetry: boolean): Promise<void> {
		const connection = this.#connection;
		if (!connection || this.#stopped) return;
		try {
			await connection.start();
			this.#attempt = 0;
			this.status = 'connected';
			await this.#resubscribe();
			if (isRetry) this.#emitResynced();
		} catch {
			if (this.#stopped) return;
			this.status = this.#attempt === 0 && !isRetry ? 'offline' : 'reconnecting';
			this.#scheduleStart();
		}
	}

	#scheduleStart(): void {
		clearTimeout(this.#retryTimer);
		const delay = retryDelay(++this.#attempt);
		this.#retryTimer = setTimeout(() => void this.#tryStart(true), delay);
	}

	async #afterReconnect(): Promise<void> {
		this.status = 'connected';
		await this.#resubscribe();
		this.#emitResynced();
	}

	async #resubscribe(): Promise<void> {
		const topics = this.topics;
		if (topics.length) await this.#subscribeNow(topics);
		if (this.#currentPresence()) await this.#sendPresence();
	}

	/** Subscribes on the current connection; confirmed topics release the subscribers that waited for them. */
	async #subscribeNow(topics: string[]): Promise<void> {
		const connection = this.#connection;
		if (!(await this.#invoke('Subscribe', topics)) || connection !== this.#connection) return;
		for (const topic of topics) if (this.#topics.has(topic)) this.#confirmed.add(topic);
		for (const waiter of [...this.#waiting]) {
			if (!waiter.topics.every((topic) => this.#confirmed.has(topic))) continue;
			this.#waiting.delete(waiter);
			waiter.call();
		}
	}

	async #sendPresence(): Promise<void> {
		try {
			await this.#connection?.invoke('SetPresence', this.#currentPresence());
		} catch {
			// Sent again after the next reconnect.
		}
	}

	#emitResynced(): void {
		for (const handler of this.#resynced) handler();
	}

	/** False when the call failed (the next reconnect resubscribes everything) or there is no connection. */
	async #invoke(method: 'Subscribe' | 'Unsubscribe', topics: string[]): Promise<boolean> {
		const connection = this.#connection;
		if (!connection) return false;
		try {
			await connection.invoke<SubscribeResult>(method, topics);
			return true;
		} catch {
			return false;
		}
	}

	#dispatch(event: HubEvent): void {
		for (const handler of this.#handlers.get(event.type) ?? []) handler(event);
		for (const handler of this.#handlers.get('*') ?? []) handler(event);
	}
}

const retryPolicy: IRetryPolicy = {
	nextRetryDelayInMilliseconds: (context) => retryDelay(context.previousRetryCount)
};

/** A SignalR connection to `/hubs/events` (WebSockets only). */
export function createSignalRConnection(
	baseUrl: string,
	token: () => string | null
): HubConnectionLike {
	return new HubConnectionBuilder()
		.withUrl(`${baseUrl}/hubs/events`, {
			transport: HttpTransportType.WebSockets,
			skipNegotiation: true,
			withCredentials: true,
			accessTokenFactory: () => token() ?? ''
		})
		.withAutomaticReconnect(retryPolicy)
		.configureLogging(LogLevel.Warning)
		.build();
}

let hub: RealtimeHub | undefined;

/** The app-wide hub, created on first use. */
export function useHub(create?: () => HubConnectionLike): RealtimeHub {
	if (!hub) {
		if (!create) throw new Error('The realtime hub is not set up yet.');
		hub = new RealtimeHub(create);
	}
	return hub;
}
