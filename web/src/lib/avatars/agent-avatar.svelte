<script lang="ts">
	import { onDestroy, untrack } from 'svelte';
	import { cn } from '#lib/utils.ts';
	import { Avatomo, type AvatomoAvatar, type AvatomoGaze } from './avatomo.ts';
	import { preferences, type AvatarLook } from '#lib/state/preferences.svelte.ts';
	import type { ReactionBatch } from './agent-life.svelte.ts';
	import { neutralExpression, type AgentExpression, type AvatarGaze } from './expression.ts';
	import { liveBudget } from './live-budget.svelte.ts';
	import { applyMotion, deviceMotion, reactionAmplitude, resolveMotion } from './motion.svelte.ts';
	import { avatarLookOptions } from './look.ts';
	import { themeInks } from './theme-inks.svelte.ts';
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
		reaction = null,
		doze = false,
		yieldsLive = false,
		look: lookOverride,
		outline: outlineOverride,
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
		/** One-shot reactions (from `agentLife.reactions`); each batch plays once, never one that was there before. */
		reaction?: ReactionBatch | null;
		/** Idle in the room: dozes after 5 minutes without user input when the motion preference is lively. */
		doze?: boolean;
		/** The rail's avatars: with the live budget full, an avatar of the page takes this one's place (§6.3). */
		yieldsLive?: boolean;
		/** Overrides the avatar look preference (the picker in Settings → Appearance). */
		look?: AvatarLook;
		/** Overrides the avatar outline preference. */
		outline?: boolean;
		class?: string;
	} = $props();

	const device = deviceMotion();
	const motion = $derived(resolveMotion(preferences.appearance.avatarMotion, device));
	const shown = $derived(applyMotion(expression, motion));

	const drawn = $derived(effectiveSeed(seed, agentId));
	// The look in the theme's colors, so it follows light and dark, the accent and an app theme.
	const drawing = $derived(
		avatarLookOptions(
			lookOverride ?? preferences.appearance.avatarLook,
			outlineOverride ?? preferences.appearance.avatarOutline,
			themeInks.current
		)
	);
	// Still motion and archived agents are static everywhere; otherwise `live` asks for it and `auto` from 40 px (§6.3).
	const wantsLive = $derived(
		motion !== 'still' && !expression.still && (mode === 'live' || (mode === 'auto' && size >= 40))
	);
	const holder = Symbol('avatar');
	let live = $state(false);
	let host = $state<HTMLElement>();
	let avatar = $state.raw<AvatomoAvatar | null>(null);

	const look = $derived<AvatomoGaze>(gaze ?? shown.gaze);
	const entering = $derived(shown.state);
	const sleepAfter = $derived(doze && motion === 'lively' ? 5 * 60_000 : 0);
	// Batches that were there before this avatar was drawn are not played.
	let played = untrack(() => reaction?.id ?? 0);
	let entered: AgentExpression['state'] = undefined;

	$effect(() => {
		if (wantsLive) {
			// Reads the budget's holders, so a waiting avatar tries again when a place is given back.
			live = liveBudget.claim(holder, yieldsLive);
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
				mood: shown.mood,
				gaze: look,
				interactive,
				sleepAfter,
				...drawing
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
	$effect(() => {
		const options = drawing;
		if (!avatar || !host) return;
		const current = avatar.lookOptions;
		if (
			(current.look ?? 'shaded') !== options.look ||
			current.color !== options.color ||
			current.paper !== options.paper ||
			current.line !== options.line
		) {
			avatar.setLook(options);
			hideSvg(host);
		}
	});
	// Only real changes go to avatomo: setMood ends a running emote, setGaze restarts the wandering.
	$effect(() => {
		const mood = shown.mood;
		if (avatar && avatar.mood !== mood) avatar.setMood(mood);
	});
	$effect(() => {
		const target = look;
		if (avatar && avatar.gaze !== target) avatar.setGaze(target);
	});
	$effect(() => {
		avatar?.set({ interactive, sleepAfter });
	});
	$effect(() => {
		avatar?.talk(shown.talking);
	});
	$effect(() => {
		const batch = reaction;
		if (!avatar || !batch || batch.id <= played) return;
		played = batch.id;
		const amp = reactionAmplitude(motion, device.reducedMotion);
		untrack(() => {
			for (const item of batch.items) {
				if (item.emote) avatar?.emote(item.emote.mood, item.emote.ms);
				if (item.react) avatar?.react(item.react, amp);
			}
		});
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
		data-mood={shown.mood}
		data-look={drawing.look}
		data-outline={drawing.line ? '' : undefined}
	></span>
{:else}
	<img
		src={staticAvatar(drawn, shown.mood, drawing)}
		alt={label ?? ''}
		width={size}
		height={size}
		draggable="false"
		class={cn('inline-block shrink-0 select-none', expression.dimmed && 'grayscale-60', className)}
		style:width="{size}px"
		style:height="{size}px"
		data-avatar="static"
		data-seed={drawn}
		data-mood={shown.mood}
		data-look={drawing.look}
		data-outline={drawing.line ? '' : undefined}
	/>
{/if}
