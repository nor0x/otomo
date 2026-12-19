<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';

	let { props }: ComponentRenderProps<PropsOf<'Code'>> = $props();

	// A fence longer than any backtick run in the code, so the code cannot close it.
	const fenced = $derived.by(() => {
		const longest = Math.max(2, ...(props.code.match(/`+/g) ?? []).map((run) => run.length));
		const fence = '`'.repeat(longest + 1);
		const language = (props.language ?? '').replace(/[^\w+#.-]/g, '');
		return `${fence}${language}\n${props.code}\n${fence}`;
	});
</script>

<div class="min-w-0" data-ou="Code"><Markdown source={fenced} /></div>
