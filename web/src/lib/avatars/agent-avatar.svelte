<script lang="ts">
	import { onDestroy, untrack } from 'svelte';
	import { cn } from '#lib/utils.ts';
	import { Avatomo, type AvatomoAvatar, type AvatomoGaze } from './avatomo.ts';
	import { neutralExpression, type AgentExpression, type AvatarGaze } from './expression.ts';
	import { liveBudget } from './live-budget.svelte.ts';
	import { effectiveSeed } from './seeds.ts';
	import { staticAvatar } from './static-cache.ts';

	// The only component that renders avatars (spec 23 §5.3). Living avatars are avatomo's animated Avatar, static ones
	// an <img> of avatomo's toDataURI. Decorative unless `label` is given (§6.3).

	let {
		seed,
		agentId = null,
		size = 40,
		mode = 'auto',
		expression = neutralExpression,
		label = null,
		gaze,
		interactive = false,
		class: className
	}: {
		/** The agent's avatar seed; an invalid or missing one draws the face of `agentId`. */
		seed: string | null | undefined;
		agentId?: string | null;
		/** Pixels. */
		size?: number;
		/** `auto` is living from 40 px while the page's live budget has room (§6.3). */
		mode?: 'auto' | 'live' | 'static';
		expression?: AgentExpression;
		/** null: decorative (hidden from assistive technology); a string: an image with that name. */
		label?: string | null;
		/** Overrides the expression's gaze. */
		gaze?: AvatarGaze;
		/** Clicks poke it (room and profile only). Always passed to avatomo, whose own default is true. */
		interactive?: boolean;
		class?: string;
	} = $props();

	const drawn = $derived(effectiveSeed(seed, agentId));
	const wantsLive = $derived(mode === 'live' || (mode === 'auto' && size >= 40));
	const holder = Symbol('avatar');
	let live = $state(false);
	let host = $state<HTMLElement>();
	let avatar = $state.raw<AvatomoAvatar | null>(null);

	const look = $derived<AvatomoGaze>(gaze ?? expression.gaze);
	const entering = $derived(expression.state);
	let entered: AgentExpression['state'] = undefined;

	$effect(() => {
		if (wantsLive) {
			// Reads the budget's holders, so a waiting avatar tries again when a place is given back.
			live = liveBudget.claim(holder);
		} else {
			liveBudget.release(holder);
			live = false;
		}
	});
	onDestroy(() => liveBudget.release(holder));

	/** avatomo labels its <svg> with the seed on every build; the label belongs to this component (§6.3). */
	function hideSvg(element: HTMLElement) {
		const svg = element.querySelector('svg');
		if (svg && svg.getAttribute('aria-hidden') !== 'true') {
			svg.setAttribute('aria-hidden', 'true');
			svg.removeAttribute('aria-label');
			svg.removeAttribute('role');
		}
	}

	$effect(() => {
		if (!live || !host) return;
		const element = host;
		const created = Avatomo.create(
			element,
			untrack(() => ({
				seed: drawn,
				mood: expression.mood,
				gaze: look,
				interactive
			}))
		);
		hideSvg(element);
		// A rebuild (setSeed) replaces the <svg>; hide every new one, also ones this component did not ask for.
		const observer = new MutationObserver(() => hideSvg(element));
		observer.observe(element, { childList: true });
		avatar = created;
		return () => {
			observer.disconnect();
			created.destroy();
			avatar = null;
		};
	});

	$effect(() => {
		if (!avatar || !host) return;
		if (avatar.seed !== drawn) {
			avatar.setSeed(drawn);
			hideSvg(host);
		}
	});
	// Only real changes go to avatomo: setMood ends a running emote, setGaze restarts the wandering.
	$effect(() => {
		const mood = expression.mood;
		if (avatar && avatar.mood !== mood) avatar.setMood(mood);
	});
	$effect(() => {
		const target = look;
		if (avatar && avatar.gaze !== target) avatar.setGaze(target);
	});
	$effect(() => {
		avatar?.set({ interactive });
	});
	$effect(() => {
		avatar?.talk(expression.talking);
	});
	$effect(() => {
		// `alert` jumps once on entering it, not on every new expression object.
		const next = entering;
		if (!avatar) return;
		if (next === 'alert' && entered !== 'alert') untrack(() => avatar?.setState('alert', look));
		entered = next;
	});
</script>

{#if live}
	<span
		bind:this={host}
		class={cn('inline-block shrink-0', expression.dimmed && 'grayscale-60', className)}
		style:width="{size}px"
		style:height="{size}px"
		role={label ? 'img' : undefined}
		aria-label={label ?? undefined}
		aria-hidden={label ? undefined : 'true'}
		data-avatar="live"
		data-seed={drawn}
		data-mood={expression.mood}
	></span>
{:else}
	<img
		src={staticAvatar(drawn, expression.mood)}
		alt={label ?? ''}
		width={size}
		height={size}
		draggable="false"
		class={cn('inline-block shrink-0 select-none', expression.dimmed && 'grayscale-60', className)}
		style:width="{size}px"
		style:height="{size}px"
		data-avatar="static"
		data-seed={drawn}
		data-mood={expression.mood}
	/>
{/if}
