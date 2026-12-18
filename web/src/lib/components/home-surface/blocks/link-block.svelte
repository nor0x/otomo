<script lang="ts">
	import {
		Bot,
		BookOpen,
		BriefcaseBusiness,
		CalendarClock,
		House,
		Inbox,
		Library,
		MessageSquarePlus,
		Monitor,
		Settings
	} from '@lucide/svelte';
	import type { Component } from 'svelte';
	import { stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent, routeFor } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `link` (spec 26 §5.4, §6.6): a button to a named route of the app; never a raw path.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['agents']);
	const icons: Record<string, Component> = {
		agent: Bot,
		chat: MessageSquarePlus,
		computer: Monitor,
		inbox: Inbox,
		library: Library,
		jobs: CalendarClock,
		job: BriefcaseBusiness,
		knowledge: BookOpen,
		settings: Settings,
		home: House
	};
	const agent = $derived(findAgent(home.data.agents, options.agent));
	const href = $derived(
		routeFor(stringOption(options, 'to') ?? '', { agent: agent?.id, id: options.id })
	);
	const Icon = $derived(icons[stringOption(options, 'icon') ?? '']);
</script>

{#if href}
	<a
		{href}
		class="inline-flex items-center gap-2 rounded-md border bg-surface px-3 py-2 text-sm font-medium hover:bg-accent"
		data-testid="home-link"
	>
		{#if Icon}<Icon class="size-4" />{/if}
		{stringOption(options, 'label') ?? t('home.link.open')}
	</a>
{:else}
	<BlockNote kind="notFound">{t('home.link.invalid')}</BlockNote>
{/if}
