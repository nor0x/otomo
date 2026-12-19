<script lang="ts">
	import { onDestroy, untrack } from 'svelte';
	import { MonitorOff, Moon } from '@lucide/svelte';
	import { screenSnapshot, watchScreenUrl } from '#lib/api/home.ts';
	import { intOption, stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';
	import { screenBudget } from './screen-budget.svelte.ts';

	// `screen` (spec 26 §6.8): an agent computer's screen, view-only. `live` streams through the passive stream while
	// a slot of the tab's budget of 4 is free (else snapshots); `snapshot` polls every `interval` seconds. Both run only
	// while the block is visible and the tab is shown, and neither starts a sandbox or keeps one awake. A sleeping
	// computer shows its last snapshot, dimmed.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['agents']);
	const agent = $derived(findAgent(home.data.agents, options.agent));
	const wantsLive = $derived(stringOption(options, 'mode') !== 'snapshot');
	const interval = $derived(intOption(options, 'interval', 15, 5, 300) * 1000);

	let element = $state<HTMLElement>();
	let inView = $state(false);
	let tabShown = $state(typeof document === 'undefined' || document.visibilityState === 'visible');
	let image = $state<string | null>(null);
	const holder = Symbol('screen');
	let live = $state(false);

	const active = $derived(!!agent && agent.screen === 'live' && inView && tabShown);

	function show(url: string | null) {
		if (!url) return;
		if (image) URL.revokeObjectURL(image);
		image = url;
	}

	$effect(() => {
		const node = element;
		if (!node || typeof IntersectionObserver === 'undefined') {
			inView = true;
			return;
		}
		const observer = new IntersectionObserver(
			(entries) => (inView = entries.some((e) => e.isIntersecting))
		);
		observer.observe(node);
		return () => observer.disconnect();
	});

	const onVisibility = () => (tabShown = document.visibilityState === 'visible');
	if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibility);

	// Live: one stream while active and a slot is free.
	$effect(() => {
		if (!active || !wantsLive || !agent) {
			live = false;
			return;
		}
		if (!untrack(() => screenBudget.acquire(holder))) {
			// Try again when a slot frees up.
			void screenBudget.holders.length;
			live = false;
			return;
		}
		live = true;
		const socket = new WebSocket(watchScreenUrl(agent.id));
		socket.binaryType = 'arraybuffer';
		socket.onmessage = (event) => {
			if (!(event.data instanceof ArrayBuffer)) return;
			const bytes = new Uint8Array(event.data);
			if (bytes[0] === 1)
				show(URL.createObjectURL(new Blob([bytes.subarray(1)], { type: 'image/jpeg' })));
		};
		socket.onclose = () => (live = false);
		return () => {
			socket.close();
			untrack(() => screenBudget.release(holder));
			live = false;
		};
	});

	// Snapshots: when not streaming, poll while active.
	$effect(() => {
		if (!active || live || !agent) return;
		const id = agent.id;
		let stopped = false;
		const tick = async () => {
			const url = await screenSnapshot(id).catch(() => null);
			if (stopped) {
				if (url) URL.revokeObjectURL(url);
				return;
			}
			show(url);
		};
		void tick();
		const timer = setInterval(() => void tick(), interval);
		return () => {
			stopped = true;
			clearInterval(timer);
		};
	});

	onDestroy(() => {
		if (typeof document !== 'undefined')
			document.removeEventListener('visibilitychange', onVisibility);
		screenBudget.release(holder);
		if (image) URL.revokeObjectURL(image);
	});
</script>

<div
	bind:this={element}
	class="relative flex min-h-24 flex-1 items-center justify-center overflow-hidden rounded-md bg-muted"
	data-testid="home-screen"
	data-mode={live ? 'live' : 'snapshot'}
	data-screen={agent?.screen ?? 'none'}
>
	{#if !agent}
		{#if home.data.agents}
			<BlockNote kind="notFound">
				{t('home.block.agentNotFound', { ref: stringOption(options, 'agent') ?? '' })}
			</BlockNote>
		{/if}
	{:else}
		{#if image}
			<img
				src={image}
				alt={t('home.screen.alt', { name: agent.name })}
				class={['h-full w-full object-contain', agent.screen !== 'live' && 'opacity-40 grayscale']}
			/>
		{/if}
		{#if agent.screen === 'asleep'}
			<span class="absolute flex items-center gap-1 rounded bg-background/80 px-2 py-1 text-xs">
				<Moon class="size-3" />{t('home.screen.asleep')}
			</span>
		{:else if agent.screen === 'none'}
			<span class="flex items-center gap-1 text-xs text-muted-foreground">
				<MonitorOff class="size-3" />{t('home.screen.none')}
			</span>
		{/if}
		<a
			href="/agents/{agent.id}/computer"
			class="absolute right-1 bottom-1 rounded bg-background/80 px-1.5 py-0.5 text-xs underline"
		>
			{t('home.screen.takeOver')}
		</a>
	{/if}
</div>
