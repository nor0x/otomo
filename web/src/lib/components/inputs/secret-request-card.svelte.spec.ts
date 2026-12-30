import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import type { InputRequest, SecretPayload } from '#lib/api/inputs.ts';
import SecretRequestCard from './secret-request-card.svelte';

// The secret card (spec 30 §7, SS-08) against a fake server.

const server = vi.hoisted(() => ({
	provided: [] as { id: string; value: string; ttlMinutes: number }[],
	cancelled: [] as string[],
	forgotten: [] as { threadId: string; agentId: string; name: string }[]
}));

vi.mock('#lib/api/inputs.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/inputs.ts')>();
	return {
		...original,
		cancelInputRequest: (id: string) => {
			server.cancelled.push(id);
			return Promise.resolve();
		},
		getInputRequest: (id: string) => Promise.resolve({ id } as InputRequest)
	};
});

vi.mock('#lib/api/session-secrets.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/session-secrets.ts')>();
	return {
		...original,
		provideSecret: (id: string, value: string, ttlMinutes: number) => {
			server.provided.push({ id, value, ttlMinutes });
			return Promise.resolve();
		},
		forgetSessionSecret: (threadId: string, agentId: string, name: string) => {
			server.forgotten.push({ threadId, agentId, name });
			return Promise.resolve();
		}
	};
});

const id = '01900000-0000-7000-8000-000000000010';
const value = 'ghp_0123456789abcdef';

const secret = (more: Partial<SecretPayload> = {}): SecretPayload => ({
	kind: 'Secret',
	name: 'GITHUB_TOKEN',
	reason: 'I need a token with `repo` scope to push the branch.',
	allowedHosts: ['api.github.com'],
	ttlMinutes: 120,
	replaces: false,
	source: 'Tool',
	...more
});

beforeEach(() => {
	server.provided = [];
	server.cancelled = [];
	server.forgotten = [];
});

describe('secret card', () => {
	it('shows the name, the reason as the agent says it and the hosts', async () => {
		const screen = await render(SecretRequestCard, { id, payload: secret(), agentName: 'Coder' });
		await expect
			.poll(() => screen.getByTestId('secret-name').element().textContent)
			.toContain('GITHUB_TOKEN');
		await expect.element(screen.getByText('The agent says')).toBeVisible();
		await expect
			.poll(() => screen.getByTestId('secret-hosts').element().textContent)
			.toContain('api.github.com');
		expect(screen.getByTestId('secret-replaces').query()).toBeNull();
	});

	it('says when it replaces a secret and when the secret is for the sandbox only', async () => {
		const screen = await render(SecretRequestCard, {
			id,
			payload: secret({ replaces: true, allowedHosts: [] })
		});
		await expect.element(screen.getByTestId('secret-replaces')).toBeVisible();
		expect(screen.getByTestId('secret-hosts').element().textContent).not.toContain(
			'api.github.com'
		);
	});

	it("says when the value overrides the agent's own variable (spec 32)", async () => {
		const screen = await render(SecretRequestCard, {
			id,
			payload: secret({ overridesAgentSecret: true })
		});
		await expect
			.poll(() => screen.getByTestId('secret-overrides-agent').element().textContent)
			.toContain("Overrides GITHUB_TOKEN from the agent's settings");
	});

	it('hides the value until shown and warns about short values', async () => {
		const screen = await render(SecretRequestCard, { id, payload: secret() });
		const field = screen.getByTestId('secret-value');
		await expect.element(field).toHaveAttribute('type', 'password');
		await expect.element(field).toHaveAttribute('autocomplete', 'off');
		await expect.element(field).toHaveAttribute('spellcheck', 'false');
		await screen.getByTestId('secret-toggle').click();
		await expect.element(field).toHaveAttribute('type', 'text');
		await screen.getByTestId('secret-toggle').click();
		await expect.element(field).toHaveAttribute('type', 'password');

		await field.fill('abc');
		await expect.element(screen.getByTestId('secret-short')).toBeVisible();
		await field.fill(value);
		expect(screen.getByTestId('secret-short').query()).toBeNull();
	});

	it('provides the value with the chosen lifetime and never shows it afterwards', async () => {
		const resolved = vi.fn();
		const screen = await render(SecretRequestCard, {
			id,
			payload: secret(),
			agentId: 'a',
			threadId: 't',
			onresolved: resolved
		});
		await screen.getByTestId('secret-value').fill(value);
		await screen.getByTestId('secret-ttl').selectOptions('480');
		await screen.getByTestId('secret-provide').click();

		await expect
			.poll(() => screen.getByTestId('secret-summary').element().textContent)
			.toContain('GITHUB_TOKEN');
		expect(server.provided).toEqual([{ id, value, ttlMinutes: 480 }]);
		expect(resolved).toHaveBeenCalledOnce();
		expect(screen.getByTestId('secret-value').query()).toBeNull();
		expect(screen.container.innerHTML).not.toContain(value);

		await screen.getByTestId('secret-forget').click();
		await expect.element(screen.getByTestId('secret-forget')).not.toBeInTheDocument();
		expect(server.forgotten).toEqual([{ threadId: 't', agentId: 'a', name: 'GITHUB_TOKEN' }]);
	});

	it("keeps the agent's lifetime by default and declines without sending a value", async () => {
		const screen = await render(SecretRequestCard, { id, payload: secret() });
		await expect.element(screen.getByTestId('secret-ttl')).toHaveValue('120');
		await screen.getByTestId('secret-decline').click();
		await expect
			.poll(() => screen.getByTestId('secret-summary').element().textContent)
			.toContain('Declined');
		expect(server.cancelled).toEqual([id]);
		expect(server.provided).toEqual([]);
	});

	it('collapses answered requests to one line', async () => {
		const screen = await render(SecretRequestCard, {
			id,
			payload: secret(),
			resolution: { answeredBy: 'Timeout', response: null }
		});
		await expect
			.poll(() => screen.getByTestId('secret-summary').element().textContent)
			.toContain('GITHUB_TOKEN');
		expect(screen.getByTestId('secret-value').query()).toBeNull();
		expect(screen.getByTestId('secret-forget').query()).toBeNull();
	});
});
