<script lang="ts">
	import AgentAvatar from '../../lib/avatars/agent-avatar.svelte';

	// Ten faces, each three times as a living and three times as a static avatar.
	const seeds = Array.from({ length: 10 }, (_, i) => `gallery-${i}`);
	const repeated = [...seeds, ...seeds, ...seeds];
	const moods = ['neutral', 'happy', 'thinking', 'alert', 'sleep'] as const;
</script>

<h1>Avatars</h1>
<section aria-labelledby="living">
	<h2 id="living">Living</h2>
	<div data-testid="living">
		{#each repeated as seed, i (i)}
			<AgentAvatar {seed} size={48} interactive={i % 2 === 0} />
		{/each}
	</div>
</section>
<section aria-labelledby="static">
	<h2 id="static">Static</h2>
	<div data-testid="static">
		{#each repeated as seed, i (i)}
			<AgentAvatar
				{seed}
				size={28}
				label={i === 0 ? 'Gallery agent' : null}
				expression={{
					mood: moods[i % moods.length],
					gaze: 'none',
					talking: false,
					dimmed: i % 7 === 0
				}}
			/>
		{/each}
	</div>
</section>
