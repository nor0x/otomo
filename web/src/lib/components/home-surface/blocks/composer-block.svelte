<script lang="ts">
	import CrewComposer from '#lib/components/room/crew-composer.svelte';
	import { stringOption } from '#lib/home/block-context.ts';
	import { getRoomData } from '#lib/home/room-data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `composer` (spec 26 §5.4): the crew composer of spec 23 §7.2; with `agent`, it writes to that agent only.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const room = getRoomData();
	const agents = $derived.by(() => {
		const active = room.roomAgents.filter((a) => a.enabled !== false);
		if (!options.agent) return active;
		const one = findAgent(active, options.agent);
		return one ? [one] : [];
	});
</script>

<div data-testid="home-composer">
	{#if agents.length}
		<CrewComposer {agents} />
	{:else if !room.status.isPending}
		<BlockNote kind="notFound">
			{t('home.block.agentNotFound', { ref: stringOption(options, 'agent') ?? '' })}
		</BlockNote>
	{/if}
</div>
