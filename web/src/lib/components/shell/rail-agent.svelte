<script lang="ts">
	import { MessageSquare, SquarePen, UserRound } from '@lucide/svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import type { RailAgent } from './rail-agents.svelte.ts';

	// One agent in the rail (spec 23 §7.1): its living avatar (40 px collapsed, 32 px with the name and one line of
	// activity when expanded), a bar on the left edge while its space is open, a badge with its pending input
	// requests, and on hover or focus a card with its description, activity and links. Alt+↑/↓ on the link moves it.

	let {
		entry,
		expanded,
		active,
		cards = true,
		dragging = false,
		dimmed = false,
		onnavigate,
		onmove,
		ondragstart,
		ondragend,
		ondragover,
		ondrop
	}: {
		entry: RailAgent;
		expanded: boolean;
		active: boolean;
		/** Whether hover and focus show the card (not in the tablet's overlay). */
		cards?: boolean;
		/** Some agent is being dragged: no cards meanwhile. */
		dragging?: boolean;
		/** This agent is being dragged. */
		dimmed?: boolean;
		onnavigate?: () => void;
		/** Alt+↑ (-1) or Alt+↓ (1). */
		onmove: (delta: -1 | 1) => void;
		ondragstart: (event: DragEvent) => void;
		ondragend: () => void;
		ondragover: (event: DragEvent) => void;
		ondrop: (event: DragEvent) => void;
	} = $props();

	const agent = $derived(entry.agent);
	const label = $derived(
		entry.pending > 0
			? t('rail.agentWaiting', { name: agent.name, count: entry.pending })
			: agent.name
	);
	const line = $derived(
		entry.activity ?? (agent.lastActivityAt ? ago(agent.lastActivityAt) : t('rail.noActivity'))
	);

	let item = $state<HTMLLIElement>();
	let card = $state<{ top: number; left: number } | null>(null);
	let hideTimer: ReturnType<typeof setTimeout> | undefined;

	function show() {
		clearTimeout(hideTimer);
		if (!cards || dragging || !item) return;
		const rect = item.getBoundingClientRect();
		const rail = item.closest('[data-rail]')?.getBoundingClientRect();
		card = { top: rect.top, left: (rail?.right ?? rect.right) + 4 };
	}

	function hide(now = false) {
		clearTimeout(hideTimer);
		if (now) card = null;
		else hideTimer = setTimeout(() => (card = null), 150);
	}

	/** Keyboard focus shows the card; a click's focus does not, so the card does not stay over the page opened. */
	function onfocusin(event: FocusEvent) {
		if ((event.target as HTMLElement | null)?.matches(':focus-visible')) show();
	}

	function onfocusout(event: FocusEvent) {
		if (!item?.contains(event.relatedTarget as Node | null)) hide(true);
	}

	function onkeydown(event: KeyboardEvent) {
		if (event.key === 'Escape' && card) {
			hide(true);
			return;
		}
		if (!event.altKey || (event.key !== 'ArrowUp' && event.key !== 'ArrowDown')) return;
		event.preventDefault();
		hide(true);
		onmove(event.key === 'ArrowUp' ? -1 : 1);
	}
</script>

<!-- Dragging reorders the rail; the keyboard way is Alt+↑/↓ on the link. Pointer, focus and key events of the link
	 and its card meet here. -->
<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<li
	bind:this={item}
	class={cn('relative', dimmed && 'opacity-50')}
	data-testid="rail-agent"
	data-agent={agent.id}
	draggable="true"
	ondragstart={(event) => {
		hide(true);
		ondragstart(event);
	}}
	{ondragend}
	{ondragover}
	{ondrop}
	onpointerenter={show}
	onpointerleave={() => hide()}
	{onfocusin}
	{onfocusout}
	{onkeydown}
>
	{#if active}
		<span
			class="absolute top-1/2 left-0 h-7 w-1 -translate-y-1/2 rounded-r bg-primary"
			aria-hidden="true"
		></span>
	{/if}
	<a
		href="/agents/{agent.id}"
		onclick={() => {
			hide(true);
			onnavigate?.();
		}}
		aria-current={active ? 'page' : undefined}
		aria-label={expanded ? undefined : label}
		aria-keyshortcuts="Alt+ArrowUp Alt+ArrowDown"
		data-testid="rail-agent-link"
		class={cn(
			'flex items-center gap-3 rounded-lg py-1.5 transition-colors hover:bg-muted',
			expanded ? 'mx-2 px-2' : 'mx-auto w-14 justify-center',
			active && 'bg-accent hover:bg-accent'
		)}
	>
		<span class="relative shrink-0">
			<AgentAvatar
				seed={agent.appearance.avatarSeed}
				agentId={agent.id}
				size={expanded ? 32 : 40}
				expression={agentLife.expressionOf(agent)}
				reaction={agentLife.reactions.get(agent.id)}
				yieldsLive
			/>
			{#if entry.pending > 0}
				<span
					class="absolute -top-1 -right-1 min-w-4 rounded-full bg-primary px-1 text-center text-[10px] leading-4 font-semibold text-primary-foreground ring-2 ring-surface"
					data-testid="rail-badge"
					aria-hidden="true"
				>
					{entry.pending}
				</span>
			{/if}
		</span>
		{#if expanded}
			<span class="flex min-w-0 flex-1 flex-col">
				<span class="truncate text-sm font-medium">{agent.name}</span>
				<span class="truncate text-xs text-muted-foreground" data-testid="rail-agent-activity">
					{line}
				</span>
			</span>
			{#if entry.pending > 0}<span class="sr-only">{label}</span>{/if}
		{/if}
	</a>

	{#if card}
		<div
			class="fixed z-50 flex w-64 flex-col gap-2 rounded-lg border bg-surface p-3 text-sm shadow-lg"
			style:top="{card.top}px"
			style:left="{card.left}px"
			data-testid="rail-card"
			role="group"
			aria-label={agent.name}
		>
			<div class="flex flex-col gap-0.5">
				<span class="font-semibold">{agent.name}</span>
				{#if agent.description}
					<span class="line-clamp-2 text-xs text-muted-foreground">{agent.description}</span>
				{/if}
			</div>
			<span class="text-xs" data-testid="rail-card-activity">{line}</span>
			<div class="flex flex-wrap gap-1">
				{#each [{ href: `/agents/${agent.id}`, label: t('rail.chat'), icon: MessageSquare }, { href: `/agents/${agent.id}/threads/new`, label: t('rail.newThread'), icon: SquarePen }, { href: `/agents/${agent.id}/profile`, label: t('rail.profile'), icon: UserRound }] as link (link.href)}
					<a
						href={link.href}
						onclick={() => {
							hide(true);
							onnavigate?.();
						}}
						class="flex items-center gap-1 rounded-md border px-2 py-1 text-xs hover:bg-muted [&_svg]:size-3.5"
					>
						<link.icon />{link.label}
					</a>
				{/each}
			</div>
		</div>
	{/if}
</li>
