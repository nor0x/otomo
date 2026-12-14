<script lang="ts">
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import RunTraceView from '#lib/components/trace/run-trace-view.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The run trace page (spec 18 §7, spec 19 §5.2 `/runs/[runId]`).

	const runId = $derived(page.params.runId ?? '');
</script>

<PageHeader title={t('trace.title')} />

<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6">
	{#key runId}
		<RunTraceView {runId} />
	{/key}
</div>
