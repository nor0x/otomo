import { describe, expect, it, vi } from 'vitest';
import type { Notification } from '#lib/api/inputs.ts';
import { InboxState, type InboxApi } from './inbox.svelte.ts';

function fakeHub() {
	const handlers = new Map<string, (event: never) => void>();
	let resynced: (() => void) | undefined;
	return {
		on: (type: string, handler: (event: never) => void) => {
			handlers.set(type, handler);
			return () => handlers.delete(type);
		},
		onResynced: (handler: () => void) => {
			resynced = handler;
			return () => (resynced = undefined);
		},
		emit: (type: string) => handlers.get(type)?.({} as never),
		resync: () => resynced?.(),
		handlers
	};
}

const note = (id: string, readAt: string | null = null): Notification => ({
	id,
	kind: 'InputRequested',
	title: 't',
	body: 'b',
	route: '/inbox',
	createdAt: '2026-01-01T00:00:00Z',
	readAt
});

describe('InboxState', () => {
	it('counts pending requests and follows input events and reconnects', async () => {
		let pending = 1;
		const markRead = vi.fn(() => Promise.resolve());
		const api: InboxApi = {
			pendingCount: () => Promise.resolve(pending),
			listNotifications: () => Promise.resolve({ items: [note('a'), note('b')], unreadCount: 2 }),
			markNotificationRead: markRead,
			markAllNotificationsRead: vi.fn(() => Promise.resolve())
		};
		const state = new InboxState(api);
		const hub = fakeHub();
		const stop = state.start(hub);
		await vi.waitFor(() => expect(state.pending).toBe(1));
		expect(state.unread).toBe(2);

		pending = 3;
		hub.emit('inputRequest.created');
		await vi.waitFor(() => expect(state.pending).toBe(3));
		expect(state.changes).toBe(1);

		pending = 0;
		hub.resync();
		await vi.waitFor(() => expect(state.pending).toBe(0));

		await state.markRead('a');
		expect(state.unread).toBe(1);
		expect(markRead).toHaveBeenCalledWith('a');
		await state.markRead('a');
		expect(markRead).toHaveBeenCalledTimes(1);
		await state.markAllRead();
		expect(state.unread).toBe(0);
		expect(state.notifications.every((n) => n.readAt)).toBe(true);

		stop();
		expect(hub.handlers.size).toBe(0);
	});
});
