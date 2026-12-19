<script lang="ts">
	import ArtifactWidget from '#lib/components/home/widgets/artifact-widget.svelte';
	import JobStatusWidget from '#lib/components/home/widgets/job-status-widget.svelte';
	import MarkdownWidget from '#lib/components/home/widgets/markdown-widget.svelte';
	import PinnedArtifactsWidget from '#lib/components/home/widgets/pinned-artifacts-widget.svelte';
	import UsageWidget from '#lib/components/home/widgets/usage-widget.svelte';
	import InboxSummary from '#lib/components/overview/inbox-summary.svelte';
	import RunningNow from '#lib/components/overview/running-now.svelte';
	import UpcomingJobs from '#lib/components/overview/upcoming-jobs.svelte';
	import { intOption, stringOption } from '#lib/home/block-context.ts';
	import { getRoomData } from '#lib/home/room-data.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// The spec 20 widgets as blocks (spec 26 §5.4): the same components with the same data as the board.

	let { type, options = {} }: { type: string; options?: Record<string, unknown> } = $props();
	const room = getRoomData();
	const range = $derived((['24h', '7d', '30d'] as const).find((r) => r === options.range) ?? '7d');
	const artifactId = $derived(stringOption(options, 'artifactId'));
	const jobId = $derived(stringOption(options, 'jobId'));
</script>

{#if type === 'inbox'}
	<InboxSummary count={room.status.data?.pendingInputCount ?? 0} />
{:else if type === 'running-now'}
	<RunningNow agents={room.agents} runs={room.runs} />
{:else if type === 'upcoming-jobs'}
	<UpcomingJobs jobs={room.status.data?.jobs.nextRuns ?? []} agents={room.agents} />
{:else if type === 'usage'}
	<UsageWidget {range} />
{:else if type === 'pinned-artifacts'}
	<PinnedArtifactsWidget limit={intOption(options, 'limit', 6, 1, 24)} />
{:else if type === 'artifact' && artifactId}
	<ArtifactWidget {artifactId} />
{:else if type === 'job-status' && jobId}
	<JobStatusWidget {jobId} />
{:else if type === 'markdown'}
	<MarkdownWidget content={stringOption(options, 'content') ?? ''} />
{:else}
	<BlockNote kind="notFound">{t('home.block.missingOption')}</BlockNote>
{/if}
