<script lang="ts">
	import { Maximize2 } from '@lucide/svelte';
	import { shell, type SandboxPanelTab } from '#lib/state/shell.svelte.ts';
	import type { Sandbox } from '#lib/api/sandboxes.ts';
	import BrowserView from '#lib/components/browser/browser-view.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import AgentSandbox from './agent-sandbox.svelte';
	import FileBrowser from './file-browser.svelte';
	import TerminalTabs from './terminal-tabs.svelte';

	// The right panel's sandbox view (spec 19 §6.3 "Terminal fallback"): `/terminal`, `/files` and the chat header
	// open it beside the chat; the browser tab is the live view as a chat side panel (spec 10 §7).

	let { agentId, tab }: { agentId: string; tab: SandboxPanelTab } = $props();

	const tabs: SandboxPanelTab[] = ['terminal', 'files', 'browser'];
</script>

<div class="flex h-full min-h-0 flex-col gap-2" data-testid="sandbox-side-panel">
	<div class="flex items-center gap-1">
		<div class="flex items-center gap-1" role="tablist" aria-label={t('sandbox.panelTabs')}>
			{#each tabs as id (id)}
				<button
					type="button"
					role="tab"
					aria-selected={tab === id}
					class={cn(
						'rounded-md px-2 py-1 text-sm',
						tab === id ? 'bg-accent font-medium text-accent-foreground' : 'hover:bg-muted'
					)}
					onclick={() => (shell.panel = { kind: 'sandbox', agentId, tab: id })}
				>
					{t(`sandbox.tab.${id}`)}
				</button>
			{/each}
		</div>
		<span class="flex-1"></span>
		<a
			href="/agents/{agentId}/computer/{tab}"
			class="rounded-md p-1 text-muted-foreground hover:bg-muted"
			aria-label={t('sandbox.openComputer')}
			title={t('sandbox.openComputer')}
		>
			<Maximize2 class="size-4" />
		</a>
	</div>
	<AgentSandbox {agentId}>
		{#snippet children(sandbox: Sandbox)}
			{#if tab === 'terminal'}
				<TerminalTabs sandboxId={sandbox.id} class="min-h-0 flex-1" />
			{:else if tab === 'browser'}
				<BrowserView {agentId} sandboxId={sandbox.id} class="min-h-0 flex-1" />
			{:else}
				<FileBrowser sandboxId={sandbox.id} class="min-h-0 flex-1" />
			{/if}
		{/snippet}
	</AgentSandbox>
</div>
