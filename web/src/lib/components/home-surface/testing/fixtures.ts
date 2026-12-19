import type { HomeData } from '#lib/api/home.ts';
import type { WorkspaceStatus } from '#lib/api/workspace.ts';
import type { HubConnectionLike } from '#lib/realtime/hub.svelte.ts';

// Fixtures for the home block tests: home data covering every scope, and a hub connection that never connects.

export const ada = '01900000-0000-7000-8000-00000000000a';
export const kai = '01900000-0000-7000-8000-00000000000b';
export const thread1 = '01900000-0000-7000-8000-000000000101';
export const thread2 = '01900000-0000-7000-8000-000000000102';
export const base1 = '01900000-0000-7000-8000-000000000201';

const now = '2026-12-18T18:30:00Z';
const stats = { threads: 2, runsToday: 3, tokensToday: 1200, costToday: 0.02 };

export function homeData(): HomeData {
	return {
		user: {
			name: 'Sam',
			partOfDay: 'evening',
			greeting: 'Good evening',
			locale: 'en',
			timeZone: 'UTC'
		},
		workspace: { name: 'Home' },
		now,
		agents: [
			{
				id: ada,
				slug: 'ada',
				name: 'Ada',
				description: 'Researcher',
				status: 'Running',
				group: 'working',
				activity: 'Reading papers',
				activitySince: now,
				lastActiveAt: now,
				avatarSeed: 'ada-seed',
				pending: 0,
				delegatingTo: [kai],
				hasComputer: true,
				screen: 'asleep',
				stats
			},
			{
				id: kai,
				slug: 'kai',
				name: 'Kai',
				description: 'Coder',
				status: 'WaitingForInput',
				group: 'needsYou',
				activity: null,
				activitySince: null,
				lastActiveAt: now,
				avatarSeed: 'kai-seed',
				pending: 1,
				delegatingTo: [],
				hasComputer: false,
				screen: 'none',
				stats
			}
		],
		inbox: {
			count: 1,
			items: [
				{ id: 'r1', kind: 'question', agentId: kai, summary: 'Which branch?', createdAt: now }
			]
		},
		threads: {
			recent: [
				{
					id: thread1,
					title: 'Fix the login bug',
					agentId: kai,
					guestIds: [],
					state: 'waiting',
					updatedAt: now,
					lastMessagePreview: null
				},
				{
					id: thread2,
					title: 'Survey',
					agentId: ada,
					guestIds: [kai],
					state: 'running',
					updatedAt: now,
					lastMessagePreview: null
				}
			]
		},
		delegations: [
			{
				id: 'd1',
				fromAgentId: ada,
				toAgentId: kai,
				mode: 'wait',
				state: 'running',
				task: 'Write the parser',
				startedAt: now,
				endedAt: null
			},
			{
				id: 'd2',
				fromAgentId: kai,
				toAgentId: ada,
				mode: 'async',
				state: 'succeeded',
				task: 'Find sources',
				startedAt: now,
				endedAt: now
			}
		],
		jobs: { upcoming: [], recent: [] },
		artifacts: { pinned: [], recent: [] },
		knowledge: {
			bases: [
				{
					id: base1,
					name: 'Handbook',
					documents: 42,
					entities: null,
					updatedAt: now,
					agentIds: [ada]
				}
			]
		},
		prompts: [
			{ id: 'p1', name: 'summarize', description: 'Summarize a text', agentId: null },
			{ id: 'p2', name: 'review', description: 'Review code', agentId: kai }
		],
		usage: {
			today: { tokens: 1200, cost: 0.02, currency: 'USD' },
			week: { tokens: 9000, cost: 0.2, currency: 'USD' },
			byAgent: []
		}
	};
}

export function workspaceStatus(): WorkspaceStatus {
	return {
		agents: [],
		runningRuns: [],
		pendingInputCount: 3,
		jobs: { nextRuns: [] },
		sandboxEngine: { provider: 'Docker', status: 'Ok' }
	} as unknown as WorkspaceStatus;
}

/** A hub connection that never starts: the blocks under test get no events. */
export const silentConnection = (): HubConnectionLike => ({
	start: () => new Promise<void>(() => {}),
	stop: () => Promise.resolve(),
	on: () => {},
	invoke: () => new Promise(() => {}),
	onreconnecting: () => {},
	onreconnected: () => {},
	onclose: () => {}
});
