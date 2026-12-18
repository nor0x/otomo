<script lang="ts">
	import type { Snippet } from 'svelte';

	// A block's quiet message: not found, empty, loading or a load error (spec 26 §5.4).

	let {
		kind = 'empty',
		children
	}: { kind?: 'empty' | 'notFound' | 'error' | 'loading'; children: Snippet } = $props();
</script>

<p
	class={['text-sm', kind === 'error' ? 'text-destructive' : 'text-muted-foreground']}
	data-testid="home-block-note"
	data-kind={kind}
	role={kind === 'error' ? 'alert' : undefined}
>
	{@render children()}
</p>
