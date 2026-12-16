<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { Command } from 'bits-ui';
	import { Keyboard, PanelRight, SunMoon } from '@lucide/svelte';
	import { goto } from '$app/navigation';
	import { toggleMode } from 'mode-watcher';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { navItems } from './nav.ts';

	const itemClass =
		'flex cursor-pointer items-center gap-3 rounded-md px-3 py-2 text-sm data-selected:bg-accent data-selected:text-accent-foreground';
	const headingClass = 'px-3 pt-3 pb-1 text-xs font-medium text-muted-foreground';

	function run(action: () => void) {
		shell.paletteOpen = false;
		action();
	}

	const actions = [
		{ label: t('palette.toggleTheme'), icon: SunMoon, run: () => toggleMode() },
		{
			label: t('shell.toggleRightPanel'),
			icon: PanelRight,
			run: () => (shell.rightPanelOpen = !shell.rightPanelOpen)
		},
		{ label: t('palette.shortcuts'), icon: Keyboard, run: () => (shell.shortcutsOpen = true) }
	];
</script>

<Dialog bind:open={shell.paletteOpen} title={t('palette.title')} class="overflow-hidden p-0">
	<Command.Root class="flex flex-col" loop>
		<Command.Input
			class="h-12 w-full border-b bg-transparent px-4 text-sm outline-none placeholder:text-muted-foreground"
			placeholder={t('palette.placeholder')}
			data-testid="palette-input"
		/>
		<Command.List class="max-h-80 overflow-y-auto p-2" {@attach scrollable}>
			<Command.Viewport>
				<Command.Empty class="px-3 py-6 text-center text-sm text-muted-foreground">
					{t('palette.empty')}
				</Command.Empty>
				<Command.Group>
					<Command.GroupHeading class={headingClass}>{t('palette.pages')}</Command.GroupHeading>
					<Command.GroupItems>
						{#each navItems as item (item.href)}
							<Command.Item
								class={itemClass}
								value={t(item.label)}
								onSelect={() => run(() => void goto(item.href))}
							>
								<item.icon class="size-4 text-muted-foreground" />
								{t(item.label)}
							</Command.Item>
						{/each}
					</Command.GroupItems>
				</Command.Group>
				<Command.Group>
					<Command.GroupHeading class={headingClass}>{t('palette.actions')}</Command.GroupHeading>
					<Command.GroupItems>
						{#each actions as action (action.label)}
							<Command.Item class={itemClass} value={action.label} onSelect={() => run(action.run)}>
								<action.icon class="size-4 text-muted-foreground" />
								{action.label}
							</Command.Item>
						{/each}
					</Command.GroupItems>
				</Command.Group>
			</Command.Viewport>
		</Command.List>
	</Command.Root>
</Dialog>
