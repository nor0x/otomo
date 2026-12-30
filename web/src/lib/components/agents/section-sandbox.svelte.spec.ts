import { describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { AgentConfig } from '#lib/api/agents.ts';
import QueryHost from '#lib/testing/query-host.svelte';
import SectionSandbox from './section-sandbox.svelte';

// Agent editor → Sandbox & browser: the secret variables appear with the sandbox only (spec 32 §7, AE-05).

vi.mock('#lib/api/sandboxes.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/sandboxes.ts')>();
	return {
		...original,
		listSandboxTemplates: () =>
			Promise.resolve([
				{
					id: 'tpl',
					name: 'Node',
					secretEnvVars: [{ name: 'GITHUB_TOKEN', secretId: 's1', secretName: 'gh', hint: null }]
				}
			]),
		sandboxOfAgent: () => Promise.resolve(null)
	};
});

vi.mock('#lib/api/secrets.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/secrets.ts')>();
	return { ...original, listSecrets: () => Promise.resolve([]) };
});

const config = (enabled: boolean) =>
	({
		sandbox: {
			enabled,
			templateId: 'tpl',
			resources: { cpuLimit: 1, memoryMb: 1024, pidsLimit: 256 },
			idleSuspendMinutes: 30,
			secretEnv: { GITHUB_TOKEN: 's1' }
		},
		browser: { mode: 'Off' },
		tools: { enabledBuiltins: [] }
	}) as unknown as AgentConfig;

const show = (enabled: boolean) =>
	render(QueryHost, {
		props: {
			component: SectionSandbox as never,
			props: { config: config(enabled), agentId: 'a1', savedEnabled: false }
		}
	});

describe('sandbox section', () => {
	it('shows the secret variables with the sandbox on, and the template override', async () => {
		await show(true);

		await expect.element(page.getByTestId('secret-env')).toBeVisible();
		await expect.element(page.getByTestId('secret-env-overrides')).toBeVisible();
		expect(page.getByTestId('secret-env-off').elements()).toHaveLength(0);
	});

	it('asks to turn on the sandbox instead', async () => {
		await show(false);

		await expect
			.poll(() => page.getByTestId('secret-env-off').element().textContent)
			.toContain('Turn on the sandbox to use secret variables');
		expect(page.getByTestId('secret-env').elements()).toHaveLength(0);
	});
});
