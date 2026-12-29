<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import { getAgent, queryKeys } from '#lib/api/agents.ts';
	import BrowserView from '#lib/components/browser/browser-view.svelte';
	import AgentSandbox from '#lib/components/sandbox/agent-sandbox.svelte';
	import FileBrowser from '#lib/components/sandbox/file-browser.svelte';
	import PortsList from '#lib/components/sandbox/ports-list.svelte';
	import SandboxPanel from '#lib/components/sandbox/sandbox-panel.svelte';
	import TerminalTabs from '#lib/components/sandbox/terminal-tabs.svelte';
	import type { Sandbox } from '#lib/api/sandboxes.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The agent's computer (spec 19 §5 route table, spec 09 §7, spec 10 §7): sandbox status and actions, terminal,
	// files, ports and the browser live view.

	const tabs = ['terminal', 'files', 'ports', 'browser'] as const;
	type Tab = (typeof tabs)[number];

	const agentId = $derived(page.params.id ?? '');
	const tab = $derived<Tab>(
		tabs.includes(page.params.tab as Tab) ? (page.params.tab as Tab) : 'terminal'
	);
	const agentQuery = createQuery(() => ({
		queryKey: queryKeys.agent(agentId),
		queryFn: () => getAgent(agentId)
	}));
	const name = $derived(agentQuery.data?.agent.name ?? '');
</script>

<svelte:head>
	<title>{t('sandbox.computer.title', { name })}</title>
</svelte:head>

<!-- The agent space's header (spec 23 §7.3) names the agent above this page. -->
<div class="mx-auto flex h-full max-w-6xl flex-col gap-4 p-4 sm:p-6">
	<AgentSandbox {agentId}>
		{#snippet children(sandbox: Sandbox)}
			<SandboxPanel sandboxId={sandbox.id} />
			<nav class="flex gap-1 border-b" aria-label={t('sandbox.computer.tabs')}>
				{#each tabs as id (id)}
					<a
						href="/agents/{agentId}/computer/{id}"
						aria-current={tab === id ? 'page' : undefined}
						class={cn(
							'-mb-px border-b-2 px-3 py-1.5 text-sm',
							tab === id
								? 'border-primary font-medium'
								: 'border-transparent text-muted-foreground hover:text-foreground'
						)}
					>
						{t(`sandbox.tab.${id}`)}
					</a>
				{/each}
			</nav>
			{#if tab === 'terminal'}
				<TerminalTabs sandboxId={sandbox.id} class="min-h-96 flex-1" />
			{:else if tab === 'files'}
				<FileBrowser
					sandboxId={sandbox.id}
					reveal={page.url.searchParams.get('path')}
					class="min-h-96 flex-1"
				/>
			{:else if tab === 'browser'}
				<BrowserView {agentId} sandboxId={sandbox.id} class="min-h-96 flex-1" />
			{:else}
				<PortsList sandboxId={sandbox.id} />
			{/if}
		{/snippet}
	</AgentSandbox>
</div>
