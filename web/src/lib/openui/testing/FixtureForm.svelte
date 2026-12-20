<script lang="ts">
	import { setFormNameContext, type ComponentRenderProps } from '@openuidev/svelte-lang';

	// The fixtures' Form(name, children): its children write under its name.
	let { props, renderNode }: ComponentRenderProps<{ name: string; children: unknown[] }> = $props();
	setFormNameContext(() => props.name);
</script>

<form>{@render renderNode(props.children)}</form>
