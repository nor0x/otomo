<script lang="ts">
	import { api } from '#lib/api/client.ts';

	const meta = api.GET('/api/meta').then(({ data }) => data);
</script>

<main class="grid min-h-screen place-items-center">
	<div class="text-center">
		<h1 class="text-4xl font-semibold">otomo</h1>
		{#await meta then m}
			<p class="mt-2 text-sm opacity-70" data-testid="server-version">server {m?.serverVersion}</p>
		{/await}
	</div>
</main>
