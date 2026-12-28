import { describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import type { ApprovalPayload } from '#lib/api/inputs.ts';
import InputRequestCard from './input-request-card.svelte';

const approval = (more: Partial<ApprovalPayload> = {}): ApprovalPayload => ({
	kind: 'Approval',
	toolName: 'shell',
	toolSource: 'Builtin',
	arguments: {
		command: 'curl -H "Authorization: Bearer $GITHUB_TOKEN" https://api.github.com/user'
	},
	approvalKey: 'curl',
	risk: 'Write',
	reason: 'Policy: ask before write tools.',
	rememberPatterns: [],
	...more
});

describe('approval card of a shell call', () => {
	it('shows the command as written and a chip for each session secret it uses', async () => {
		const screen = await render(InputRequestCard, {
			id: '01900000-0000-7000-8000-000000000001',
			payload: approval({ sessionSecrets: ['GITHUB_TOKEN'] })
		});
		await expect.element(screen.getByTestId('approval-command')).toBeVisible();
		expect(screen.getByTestId('approval-command').element().textContent).toContain(
			'Bearer $GITHUB_TOKEN'
		);
		await expect
			.element(screen.getByTestId('approval-session-secrets'))
			.toHaveTextContent('uses session secret GITHUB_TOKEN');
	});

	it('has no chips when the command uses no session secret', async () => {
		const screen = await render(InputRequestCard, {
			id: '01900000-0000-7000-8000-000000000002',
			payload: approval()
		});
		await expect.element(screen.getByTestId('approval-command')).toBeVisible();
		expect(screen.getByTestId('approval-session-secrets').query()).toBeNull();
	});

	it('shows a chip for each agent secret the command uses (spec 32)', async () => {
		const screen = await render(InputRequestCard, {
			id: '01900000-0000-7000-8000-000000000003',
			payload: approval({ agentSecrets: ['GITHUB_TOKEN'] })
		});
		await expect
			.element(screen.getByTestId('approval-agent-secrets'))
			.toHaveTextContent('uses agent secret GITHUB_TOKEN');
		expect(screen.getByTestId('approval-session-secrets').query()).toBeNull();
	});
});
