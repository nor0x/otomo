<script lang="ts">
	import { cn } from '#lib/utils.ts';
	import { drawLogo, logo } from '#lib/avatars/logo.svelte.ts';

	// The otomo wordmark (avatomo/brand/logo-svg.mjs): the o's are avatomo faces in outline, the t and m solid strokes.
	// It is drawn inline in the current text color, so it follows the theme, the accent and an app theme. The link
	// around it calls logo.shuffle() on click for new faces (spec 23 §7.1). The drawing takes no pointer events: a
	// shuffle replaces it during the click, and SvelteKit must still find the link from the click's target.
	let { height = 22, class: className }: { height?: number; class?: string } = $props();

	const uid = $props.id();
	const drawn = $derived(drawLogo({ ink: 'currentColor', id: `logo-${uid}` }));
</script>

<span
	class={cn(
		'inline-block shrink-0 [&>svg]:pointer-events-none [&>svg]:block [&>svg]:size-full',
		className
	)}
	style="height: {height}px; width: {(height * drawn.width) / drawn.height}px"
	aria-hidden="true"
	data-testid="app-logo"
	data-faces={logo.faces.map((face) => face.seed).join(' ')}
>
	<!-- eslint-disable-next-line svelte/no-at-html-tags -- built by logo-svg.mjs from avatomo, no outside input -->
	{@html drawn.svg}
</span>
