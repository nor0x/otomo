import { describe, expect, it } from 'vitest';
import type { HubEvent } from '#lib/realtime/hub.svelte.ts';
import { AgentLife, type AgentStatusData } from './agent-life.svelte.ts';

class FakeHub {
	handlers = new Map<string, ((event: HubEvent<unknown>) => void)[]>();
	resyncHandlers: (() => void)[] = [];
	#id = 0;

	on<T>(type: string, handler: (event: HubEvent<T>) => void): () => void {
		const list = this.handlers.get(type) ?? [];
		list.push(handler as (event: HubEvent<unknown>) => void);
		this.handlers.set(type, list);
		return () => {};
	}

	onResynced(handler: () => void): () => void {
		this.resyncHandlers.push(handler);
		return () => {};
	}

	emit(type: string, data: unknown, id = String(++this.#id)): void {
		const event = { id, type, ts: '', topic: 'workspace', data } as HubEvent<unknown>;
		for (const h of this.handlers.get(type) ?? []) h(event);
	}

	resync(): void {
		for (const h of this.resyncHandlers) h();
	}
}

const status = (
	agentId: string,
	s: AgentStatusData['status'],
	extra: Partial<AgentStatusData> = {}
) => ({
	agentId,
	status: s,
	activeRunCount: s === 'Running' ? 1 : 0,
	pendingInputCount: 0,
	currentActivity: null,
	...extra
});

describe('AgentLife (spec 23 §6.2)', () => {
	it('stores agent.status and plays a completion once', () => {
		const life = new AgentLife();
		const hub = new FakeHub();
		life.start(hub);
		hub.emit('agent.status', status('a', 'Running', { currentActivity: 'Thinking…' }));
		expect(life.status.get('a')?.currentActivity).toBe('Thinking…');
		expect(life.reactions.get('a')).toBeUndefined();

		hub.emit('agent.status', status('a', 'Idle'));
		const batch = life.reactions.get('a');
		expect(batch?.items).toEqual([{ emote: { mood: 'happy', ms: 1500 }, react: 'nod' }]);

		hub.emit('agent.status', status('a', 'Idle'));
		expect(life.reactions.get('a')?.id).toBe(batch?.id);
	});

	it('no replayed reactions after a resync', () => {
		const life = new AgentLife();
		const hub = new FakeHub();
		life.start(hub);
		hub.emit('agent.status', status('a', 'Running'));
		hub.resync();
		// The state after the resync is a baseline: the run may have ended long ago.
		hub.emit('agent.status', status('a', 'Idle'));
		hub.emit('agent.status', status('b', 'Error', { lastErrorCode: 'model_auth_failed' }));
		expect(life.reactions.size).toBe(0);
		// Later real transitions react again.
		hub.emit('agent.status', status('a', 'Error'));
		expect(life.reactions.get('a')?.items).toEqual([{ react: 'shake' }]);
	});

	it('states listed by the API are baselines', () => {
		const life = new AgentLife();
		life.baseline([{ id: 'a', status: 'Running' }]);
		life.applyStatus(status('a', 'Idle'));
		expect(life.reactions.get('a')?.items[0]?.react).toBe('nod');
		life.baseline([{ id: 'a', status: 'Error' }]);
		life.applyStatus(status('a', 'Idle'));
		// A baseline never overwrites a state seen live.
		expect(life.reactions.get('a')?.items[0]?.react).toBe('nod');
	});

	it('an artifact published plays once, also when it arrives on two topics', () => {
		const life = new AgentLife();
		const hub = new FakeHub();
		life.start(hub);
		const data = { artifactId: 'x', versionId: 'v1', agentId: 'a' };
		hub.emit('artifact.published', data);
		const first = life.reactions.get('a');
		expect(first?.items).toEqual([{ emote: { mood: 'love', ms: 1500 }, react: 'bounce' }]);
		hub.emit('artifact.published', data);
		expect(life.reactions.get('a')?.id).toBe(first?.id);
		hub.resync();
		hub.emit('artifact.published', data);
		expect(life.reactions.get('a')?.id).toBe(first?.id);
	});

	it('a message sent nods', () => {
		const life = new AgentLife();
		life.messageSent('a');
		expect(life.reactions.get('a')?.items).toEqual([{ react: 'nod' }]);
	});
});
