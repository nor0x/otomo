<script lang="ts">
	import type { JobRunStatus } from '#lib/api/jobs.ts';
	import { cn } from '#lib/utils.ts';
	import { runStatusClass, runStatusLabel } from './describe.ts';

	let { status }: { status: JobRunStatus } = $props();
</script>

<span
	class={cn('inline-flex rounded-full px-2 py-0.5 text-xs font-medium', runStatusClass(status))}
	data-testid="job-run-status"
	data-status={status}
>
	{runStatusLabel(status)}
</span>
