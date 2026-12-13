import {
	listNotifications,
	markAllNotificationsRead,
	markNotificationRead,
	pendingCount,
	type Notification
} from '#lib/api/inputs.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';

/** What the inbox state needs; tests pass fakes. */
export interface InboxApi {
	pendingCount(): Promise<number>;
	listNotifications(query: {
		limit?: number;
	}): Promise<{ items: Notification[]; unreadCount: number }>;
	markNotificationRead(id: string): Promise<void>;
	markAllNotificationsRead(): Promise<void>;
}

const defaultApi: InboxApi = {
	pendingCount,
	listNotifications,
	markNotificationRead,
	markAllNotificationsRead
};

/**
 * The inbox badge and the notification center (spec 15 §7): pending input requests across agents and the user's
 * latest notifications, refreshed from `inputRequest.*` and `notification.created` events on the workspace topic.
 */
export class InboxState {
	pending = $state(0);
	unread = $state(0);
	notifications = $state<Notification[]>([]);
	/** Bumped on every input request event, so the inbox page refetches. */
	changes = $state(0);

	readonly #api: InboxApi;

	constructor(api: InboxApi = defaultApi) {
		this.#api = api;
	}

	/** Loads and follows the events; returns the cleanup. */
	start(hub: Pick<RealtimeHub, 'on' | 'onResynced'>): () => void {
		void this.refreshCount();
		void this.refreshNotifications();
		const offs = [
			hub.on('inputRequest.created', () => this.#inputChanged()),
			hub.on('inputRequest.resolved', () => this.#inputChanged()),
			hub.on('notification.created', () => void this.refreshNotifications()),
			hub.onResynced(() => {
				this.#inputChanged();
				void this.refreshNotifications();
			})
		];
		return () => offs.forEach((off) => off());
	}

	async refreshCount(): Promise<void> {
		try {
			this.pending = await this.#api.pendingCount();
		} catch {
			// Kept until the next event or reconnect.
		}
	}

	async refreshNotifications(): Promise<void> {
		try {
			const page = await this.#api.listNotifications({ limit: 20 });
			this.notifications = page.items;
			this.unread = page.unreadCount;
		} catch {
			// Kept until the next event or reconnect.
		}
	}

	async markRead(id: string): Promise<void> {
		const item = this.notifications.find((n) => n.id === id);
		if (!item || item.readAt) return;
		// eslint-disable-next-line svelte/prefer-svelte-reactivity -- a timestamp, not state
		item.readAt = new Date().toISOString();
		this.unread = Math.max(0, this.unread - 1);
		await this.#api.markNotificationRead(id);
	}

	async markAllRead(): Promise<void> {
		// eslint-disable-next-line svelte/prefer-svelte-reactivity -- a timestamp, not state
		const now = new Date().toISOString();
		for (const n of this.notifications) n.readAt ??= now;
		this.unread = 0;
		await this.#api.markAllNotificationsRead();
	}

	#inputChanged(): void {
		this.changes++;
		void this.refreshCount();
	}
}

export const inbox = new InboxState();
