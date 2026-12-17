<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { Command, computeCommandScore } from 'bits-ui';
	import {
		Keyboard,
		MessageSquarePlus,
		PanelRight,
		Plus,
		SunMoon,
		UserRound
	} from '@lucide/svelte';
	import { goto } from '$app/navigation';
	import { toggleMode } from 'mode-watcher';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import { navItems } from './nav.ts';
	import { useRailAgents } from './rail-agents.svelte.ts';

	// The command palette (spec 19 §6.2, spec 23 §7.1): agents first, with "Message @x" and "Open profile of x" once
	// something is typed; `@` as the first character shows only agents. Pages and actions follow.

	const agents = useRailAgents();
	let search = $state('');
	const onlyAgents = $derived(search.startsWith('@'));

	/** Matches without the leading `@`, so "@ad" finds Ada (`@ada`). */
	function filter(value: string, query: string, keywords?: string[]): number {
		return computeCommandScore(value, query.replace(/^@/, ''), keywords);
	}

	$effect(() => {
		if (!shell.paletteOpen) search = '';
	});

	const itemClass =
		'flex cursor-pointer items-center gap-3 rounded-md px-3 py-2 text-sm data-selected:bg-accent data-selected:text-accent-foreground';
	const headingClass = 'px-3 pt-3 pb-1 text-xs font-medium text-muted-foreground';

	function run(action: () => void) {
		shell.paletteOpen = false;
		action();
	}

	const actions = [
		{ label: t('rail.newAgent'), icon: Plus, run: () => void goto('/agents/new') },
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
	<Command.Root class="flex flex-col" loop {filter}>
		<Command.Input
			bind:value={search}
			class="h-12 w-full border-b bg-transparent px-4 text-sm outline-none placeholder:text-muted-foreground"
			placeholder={t('palette.placeholder')}
			data-testid="palette-input"
		/>
		<Command.List class="max-h-80 overflow-y-auto p-2" {@attach scrollable}>
			<Command.Viewport>
				<Command.Empty class="px-3 py-6 text-center text-sm text-muted-foreground">
					{t('palette.empty')}
				</Command.Empty>
				{#if agents.list.length}
					<Command.Group>
						<Command.GroupHeading class={headingClass}>{t('palette.agents')}</Command.GroupHeading>
						<Command.GroupItems>
							{#each agents.list as { agent } (agent.id)}
								<Command.Item
									class={itemClass}
									value={`${agent.name} @${agent.slug}`}
									keywords={[agent.slug]}
									onSelect={() => run(() => void goto(`/agents/${agent.id}`))}
								>
									<AgentAvatar
										seed={agent.appearance.avatarSeed}
										agentId={agent.id}
										size={20}
										mode="static"
									/>
									<span class="flex-1 truncate">{agent.name}</span>
									<AgentStatus status={agent.status} />
								</Command.Item>
							{/each}
							{#if search.replace(/^@/, '')}
								{#each agents.list as { agent } (agent.id)}
									<Command.Item
										class={itemClass}
										value={t('palette.message', { slug: agent.slug })}
										keywords={[agent.name]}
										onSelect={() => run(() => void goto(`/agents/${agent.id}/threads/new`))}
									>
										<MessageSquarePlus class="size-4 text-muted-foreground" />
										{t('palette.message', { slug: agent.slug })}
									</Command.Item>
									<Command.Item
										class={itemClass}
										value={t('palette.profile', { name: agent.name })}
										keywords={[agent.slug]}
										onSelect={() => run(() => void goto(`/agents/${agent.id}/settings`))}
									>
										<UserRound class="size-4 text-muted-foreground" />
										{t('palette.profile', { name: agent.name })}
									</Command.Item>
								{/each}
							{/if}
						</Command.GroupItems>
					</Command.Group>
				{/if}
				{#if !onlyAgents}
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
								<Command.Item
									class={itemClass}
									value={action.label}
									onSelect={() => run(action.run)}
								>
									<action.icon class="size-4 text-muted-foreground" />
									{action.label}
								</Command.Item>
							{/each}
						</Command.GroupItems>
					</Command.Group>
				{/if}
			</Command.Viewport>
		</Command.List>
	</Command.Root>
</Dialog>
