<script lang="ts">
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { libraryItems } from './nav.ts';

	// The Library on phones (spec 23 §7.1): until AF-11 adds its page, a sheet of the pages it holds.
</script>

<Dialog bind:open={shell.libraryOpen} side="bottom" title={t('nav.library')} class="p-4">
	<h2 class="pb-2 text-sm font-semibold">{t('nav.library')}</h2>
	<ul class="grid grid-cols-2 gap-2" data-testid="library-sheet">
		{#each libraryItems as item (item.id)}
			<li>
				<a
					href={item.href}
					onclick={() => (shell.libraryOpen = false)}
					class="flex items-center gap-2 rounded-lg border px-3 py-2.5 text-sm hover:bg-muted"
				>
					<item.icon class="size-4 text-muted-foreground" />{t(item.label)}
				</a>
			</li>
		{/each}
	</ul>
</Dialog>
