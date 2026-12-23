<script lang="ts">
	import { Info } from '@lucide/svelte';
	import type { AgentConfig } from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → Model of an external CLI agent (spec 08 §7): the CLI picks the agent's model, set in the Harness
	// section. Only the auto-approver and the conversation titles can still use the model of this section.

	let {
		cli,
		agentId,
		harnessAvailable
	}: {
		cli: NonNullable<AgentConfig['harness']['externalCli']>;
		agentId: string;
		harnessAvailable: boolean;
	} = $props();

	const name = $derived(t(`agents.harness.cli.${cli.cli}`));
</script>

<section
	class="flex items-start gap-2 rounded-lg border bg-muted/50 p-4 text-sm"
	aria-labelledby="model-harness-notice-title"
	data-testid="model-harness-notice"
>
	<Info class="mt-0.5 size-4 shrink-0" />
	<div class="flex min-w-0 flex-1 flex-col gap-1.5">
		<h3 id="model-harness-notice-title" class="font-medium">
			{t('agents.model.external.title', { cli: name })}
		</h3>
		<p class="break-words">
			{cli.model
				? t('agents.model.external.model', { model: cli.model })
				: t('agents.model.external.modelDefault')}
			{#if harnessAvailable}
				<a href="/agents/{agentId}/settings/harness" class="underline">
					{t('agents.model.external.open')}
				</a>
			{/if}
		</p>
		<p class="text-muted-foreground">{t('agents.model.external.sideTasks')}</p>
	</div>
</section>
