<script lang="ts">
	import { stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { formatDate } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';

	// `greeting` (spec 26 §5.4): "Good evening, Sam" and the date. `format`: `long` (default), `short` or `none`.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['user', 'now']);
	const part = $derived(
		home.data.user?.partOfDay === 'night' ? 'evening' : (home.data.user?.partOfDay ?? 'morning')
	);
	const format = $derived(stringOption(options, 'format') ?? 'long');
	const date = $derived(
		home.data.now && format !== 'none'
			? formatDate(
					home.data.now,
					format === 'short' ? { dateStyle: 'medium' } : { dateStyle: 'full' }
				)
			: ''
	);
</script>

{#if home.data.user}
	<div class="flex flex-col" data-testid="home-greeting">
		<span class="text-xl font-semibold">
			{t(`room.greeting.${part}` as MessageKey, { name: home.data.user.name })}
		</span>
		{#if date}<span class="text-sm text-muted-foreground">{date}</span>{/if}
	</div>
{/if}
