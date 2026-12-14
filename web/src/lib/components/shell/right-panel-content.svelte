<script lang="ts">
	import ArtifactPanel from '#lib/components/artifacts/artifact-panel.svelte';
	import SandboxSidePanel from '#lib/components/sandbox/sandbox-side-panel.svelte';
	import TracePanel from '#lib/components/trace/trace-panel.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// What the right panel shows, on desktop beside the page and below it as a sheet.
</script>

{#if shell.panel?.kind === 'sandbox'}
	{#key shell.panel.agentId}
		<SandboxSidePanel agentId={shell.panel.agentId} tab={shell.panel.tab} />
	{/key}
{:else if shell.panel?.kind === 'artifacts'}
	<ArtifactPanel
		threadId={shell.panel.threadId}
		artifactId={shell.panel.artifactId}
		versionId={shell.panel.versionId}
	/>
{:else if shell.panel?.kind === 'trace'}
	{#key `${shell.panel.agentId}:${shell.panel.threadId}`}
		<TracePanel
			agentId={shell.panel.agentId}
			threadId={shell.panel.threadId}
			runId={shell.panel.runId}
		/>
	{/key}
{:else}
	<p class="p-1 text-sm text-muted-foreground">{t('shell.rightPanelEmpty')}</p>
{/if}
