import { describe, expect, it, vi } from 'vitest';
import { ChatActionRunner, navigatePath, type ChatUiHost } from './chat-actions.ts';

const agent = '01900000-0000-7000-8000-0000000000a1';
const thread = '01900000-0000-7000-8000-0000000000b2';

function host() {
	let resolve: (ok: boolean) => void = () => {};
	const h = {
		agentId: () => agent,
		send: vi.fn(() => new Promise<boolean>((r) => (resolve = r))),
		compose: vi.fn(),
		openUrl: vi.fn(),
		copy: vi.fn(),
		goto: vi.fn(),
		refuse: vi.fn()
	} satisfies ChatUiHost;
	return { h, finish: (ok = true) => resolve(ok) };
}

const send = {
	kind: 'send' as const,
	label: 'Go',
	message: 'Go on',
	formName: 'f',
	formState: { name: { value: 'Ada' } },
	context: { orderId: 42 }
};

describe('ChatActionRunner', () => {
	it('sends a click as a UI action of its block, once per double click', async () => {
		const { h, finish } = host();
		const runner = new ChatActionRunner(h, 50);
		const first = runner.run(4, 1, send);
		void runner.run(4, 1, send);
		finish();
		await first;
		void runner.run(4, 1, send); // still cooling down
		expect(h.send).toHaveBeenCalledTimes(1);
		expect(h.send).toHaveBeenCalledWith('Go on', {
			source: { kind: 'Message', entrySeq: 4, blockIndex: 1 },
			action: 'continue_conversation',
			label: 'Go',
			formName: 'f',
			formState: { name: { value: 'Ada' } },
			context: { orderId: 42 }
		});
		// Another control or block is independent, and the same control sends again after the cooldown.
		void runner.run(4, 0, send);
		void runner.run(4, 1, { ...send, label: 'Other' });
		expect(h.send).toHaveBeenCalledTimes(3);
		await new Promise((r) => setTimeout(r, 80));
		void runner.run(4, 1, send);
		expect(h.send).toHaveBeenCalledTimes(4);
	});

	it('routes the other actions to the host', async () => {
		const { h } = host();
		const runner = new ChatActionRunner(h);
		await runner.run(1, 0, { kind: 'openUrl', url: 'https://example.com' });
		await runner.run(1, 0, { kind: 'compose', text: 'Draft' });
		await runner.run(1, 0, { kind: 'copy', text: 'Copied' });
		await runner.run(1, 0, { kind: 'navigate', route: 'thread', id: thread });
		await runner.run(1, 0, { kind: 'navigate', route: 'job', id: null });
		await runner.run(1, 0, { kind: 'download', path: 'data/x.csv' });
		expect(h.openUrl).toHaveBeenCalledWith('https://example.com');
		expect(h.compose).toHaveBeenCalledWith('Draft');
		expect(h.copy).toHaveBeenCalledWith('Copied');
		expect(h.goto).toHaveBeenCalledExactlyOnceWith(`/agents/${agent}/threads/${thread}`);
		expect(h.refuse).toHaveBeenCalledTimes(2);
		expect(h.send).not.toHaveBeenCalled();
	});
	it('sends from an artifact version and downloads only where the host can', async () => {
		const { h, finish } = host();
		const runner = new ChatActionRunner(h, 0);
		const sent = runner.runFrom({ kind: 'Artifact', artifactId: 'a1', versionNumber: 2 }, send);
		finish();
		await sent;
		expect(h.send).toHaveBeenCalledWith(
			'Go on',
			expect.objectContaining({ source: { kind: 'Artifact', artifactId: 'a1', versionNumber: 2 } })
		);
		await runner.run(1, 0, { kind: 'download', path: 'data/sales.csv' });
		expect(h.refuse).toHaveBeenCalledWith('Downloads work in artifacts only.');
		expect(runner.canSave).toBe(false);

		const download = vi.fn();
		const save = vi.fn();
		const artifact = new ChatActionRunner({ ...h, download, save });
		await artifact.run(1, 0, { kind: 'download', path: 'data/sales.csv' });
		expect(download).toHaveBeenCalledWith('data/sales.csv');
		expect(artifact.canSave).toBe(true);
		artifact.save(3, 1);
		expect(save).toHaveBeenCalledWith(3, 1);
	});
});

describe('navigatePath', () => {
	it('uses the thread agent for agent routes unless an ID names one', () => {
		expect(navigatePath('agent.profile', null, agent)).toBe(`/agents/${agent}/profile`);
		expect(navigatePath('agent', thread, agent)).toBe(`/agents/${thread}`);
		expect(navigatePath('artifact', thread, agent)).toBe(`/artifacts/${thread}`);
		expect(navigatePath('library', null, agent)).toBe('/library');
		expect(navigatePath('artifact', '../admin', agent)).toBeNull();
		expect(navigatePath('/settings', null, agent)).toBeNull();
	});
});
