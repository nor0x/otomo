<script lang="ts">
	import { onDestroy } from 'svelte';
	import { stringOption } from '#lib/home/block-context.ts';
	import { formatTime } from '#lib/i18n/format.ts';

	// `clock` (spec 26 §5.4): the time, optionally in another time zone. `format`: `HH:mm` (default), `HH:mm:ss`,
	// `h:mm a`.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const format = $derived(stringOption(options, 'format') ?? 'HH:mm');
	const timeZone = $derived.by(() => {
		const zone = stringOption(options, 'timeZone');
		if (!zone) return undefined;
		try {
			new Intl.DateTimeFormat(undefined, { timeZone: zone });
			return zone;
		} catch {
			return undefined;
		}
	});
	let now = $state(new Date());
	const timer = setInterval(() => (now = new Date()), 1000);
	onDestroy(() => clearInterval(timer));

	const text = $derived(
		formatTime(now, {
			hour: format.startsWith('h') ? 'numeric' : '2-digit',
			minute: '2-digit',
			second: format.includes('ss') ? '2-digit' : undefined,
			hour12: format.includes('a'),
			timeZone
		})
	);
</script>

<div class="flex flex-col" data-testid="home-clock">
	<time class="text-3xl font-semibold tabular-nums" datetime={now.toISOString()}>{text}</time>
	{#if timeZone}<span class="text-xs text-muted-foreground">{timeZone}</span>{/if}
</div>
