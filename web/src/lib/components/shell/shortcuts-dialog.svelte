<script lang="ts">
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Kbd from '#lib/components/ui/kbd.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';

	const mod =
		typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform) ? '⌘' : 'Ctrl';
	const shortcuts: Array<{ keys: string[]; label: MessageKey }> = [
		{ keys: [mod, 'K'], label: 'shortcuts.palette' },
		{ keys: [mod, '/'], label: 'shortcuts.help' },
		{ keys: [mod, 'Shift', 'H'], label: 'shortcuts.homeSafeMode' }
	];
</script>

<Dialog bind:open={shell.shortcutsOpen} title={t('shortcuts.title')} class="p-5">
	<h2 class="mb-4 text-base font-semibold">{t('shortcuts.title')}</h2>
	<dl class="flex flex-col gap-2">
		{#each shortcuts as shortcut (shortcut.label)}
			<div class="flex items-center justify-between gap-4 text-sm">
				<dt>{t(shortcut.label)}</dt>
				<dd class="flex gap-1">
					{#each shortcut.keys as key (key)}<Kbd>{key}</Kbd>{/each}
				</dd>
			</div>
		{/each}
	</dl>
</Dialog>
