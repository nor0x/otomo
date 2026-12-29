import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import QueryHost from '#lib/testing/query-host.svelte';
import SessionSecretsDialog from './session-secrets-dialog.svelte';

// Conversation → Secrets (spec 30 §7) with the agent's secret variables below (spec 32 §7, AE-05).

const show = (props: Record<string, unknown>) =>
	render(QueryHost, {
		props: {
			component: SessionSecretsDialog as never,
			props: { open: true, threadId: 't1', secrets: [], ...props }
		}
	});

describe('session secrets dialog', () => {
	it('lists the agent secret variables with a link to the settings and no Forget', async () => {
		await show({ agentId: 'a1', agentSecrets: ['DB_PASSWORD', 'GITHUB_TOKEN'] });

		const list = page.getByTestId('agent-secrets');
		await expect.element(list).toBeVisible();
		await expect
			.poll(() =>
				page
					.getByTestId('agent-secret')
					.elements()
					.map((e) => e.textContent?.trim())
			)
			.toEqual(['DB_PASSWORD', 'GITHUB_TOKEN']);
		await expect
			.element(page.getByTestId('agent-secrets-settings'))
			.toHaveAttribute('href', '/agents/a1/settings/sandbox');
		expect(page.getByTestId('session-secret-forget').elements()).toHaveLength(0);
	});

	it('has no agent list without variables', async () => {
		await show({ agentId: 'a1', agentSecrets: [] });

		await expect.element(page.getByTestId('session-secrets')).toBeVisible();
		expect(page.getByTestId('agent-secrets').elements()).toHaveLength(0);
	});
});
