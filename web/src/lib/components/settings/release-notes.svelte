<script lang="ts">
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { t } from '#lib/i18n/t.ts';

	/**
	 * The release notes of a newer otomo version (D84), in the Updates card and in Server updates: the changes the
	 * release workflow wrote, as Markdown from the update package or the GitHub release. Untrusted text, rendered by the
	 * sanitizing markdown component.
	 */
	let { version, notes }: { version: string; notes: string } = $props();
</script>

<section
	class="flex flex-col gap-2"
	data-testid="release-notes"
	aria-label={t('releaseNotes.title', { version })}
>
	<h3 class="text-sm font-medium">{t('releaseNotes.title', { version })}</h3>
	<div {@attach scrollable} class="max-h-72 overflow-auto rounded-md border px-3 py-2 text-sm">
		<Markdown source={notes} />
	</div>
</section>
