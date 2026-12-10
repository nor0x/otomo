<script lang="ts">
	import type { LayoutProps } from './$types';

	let { children }: LayoutProps = $props();
</script>

<div class="flex min-h-dvh items-center justify-center bg-muted/40 p-4">
	<div class="w-full max-w-sm">
		{@render children()}
	</div>
</div>
