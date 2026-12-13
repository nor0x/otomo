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
	/* eslint-enable svelte/prefer-svelte-reactivity */
	#connection: HubConnectionLike | undefined;
	#presence: string | null = null;
	#stopped = true;
	#attempt = 0;
	#retryTimer: ReturnType<typeof setTimeout> | undefined;

	constructor(create: () => HubConnectionLike) {
		this.#create = create;
	}

	/** Connects, retrying with backoff until it works or {@link stop} is called. */
	async start(): Promise<void> {
		if (!this.#stopped) return;
		this.#stopped = false;
		const connection = this.#create();
		this.#connection = connection;
		connection.on('event', (event) => this.#dispatch(event));
		connection.onreconnecting(() => {
			this.status = 'reconnecting';
		});
		connection.onreconnected(() => void this.#afterReconnect());
		connection.onclose(() => {
			if (this.#stopped) return;
			this.status = 'reconnecting';
			this.#scheduleStart();
		});
		await this.#tryStart(false);
	}

	async stop(): Promise<void> {
		this.#stopped = true;
		clearTimeout(this.#retryTimer);
		const connection = this.#connection;
		this.#connection = undefined;
		this.status = 'offline';
		await connection?.stop();
	}

	/** Subscribes to topics until the returned function is called. Topics are ref-counted. */
	subscribe(topics: string[]): () => void {
		const added = topics.filter((topic) => {
			const count = this.#topics.get(topic) ?? 0;
			this.#topics.set(topic, count + 1);
			return count === 0;
		});
		if (added.length && this.status === 'connected') void this.#invoke('Subscribe', added);

		let done = false;
		return () => {
			if (done) return;
			done = true;
			const removed = topics.filter((topic) => {
				const count = (this.#topics.get(topic) ?? 1) - 1;
				if (count <= 0) this.#topics.delete(topic);
				else this.#topics.set(topic, count);
				return count <= 0;
			});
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
		if (topics.length) await this.#invoke('Subscribe', topics);
		if (this.#presence) await this.#sendPresence();
	}

	async #sendPresence(): Promise<void> {
		try {
			await this.#connection?.invoke('SetPresence', this.#presence);
		} catch {
			// Sent again after the next reconnect.
		}
	}

	#emitResynced(): void {
		for (const handler of this.#resynced) handler();
	}

	async #invoke(method: 'Subscribe' | 'Unsubscribe', topics: string[]): Promise<void> {
		try {
			await this.#connection?.invoke<SubscribeResult>(method, topics);
		} catch {
			// The next reconnect resubscribes everything.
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
