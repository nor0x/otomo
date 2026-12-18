<script lang="ts">
	import { ChevronRight } from '@lucide/svelte';
	import { page } from '$app/state';
	import type { ArtifactPublishedPayload } from '#lib/api/artifacts.ts';
	import { kindIcons } from '#lib/artifacts/kinds.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// An `artifact.published` entry in the chat (spec 14 §7): opens the artifact, at that version, in the side panel.

	let { payload }: { payload: ArtifactPublishedPayload } = $props();

	const Icon = $derived(kindIcons[payload.kind] ?? kindIcons.Custom);
</script>

<button
	type="button"
	class="flex w-full items-center gap-3 rounded-lg border bg-surface p-3 text-left text-sm transition-colors hover:bg-muted/50"
	data-testid="artifact-card"
	data-kind={payload.kind}
	onclick={() =>
		shell.openArtifacts(
			page.params.threadId ?? null,
			payload.artifactId,
			payload.artifactVersionId
		)}
>
	<span class="rounded-md bg-accent p-2 text-accent-foreground"><Icon class="size-4" /></span>
	<span class="min-w-0 flex-1">
		<span class="block truncate font-medium">{payload.title}</span>
		<span class="block text-xs text-muted-foreground">
			{t('artifacts.card.published', { kind: t(`artifacts.kind.${payload.kind}`) })}
		</span>
	</span>
	<ChevronRight class="size-4 text-muted-foreground" />
</button>
