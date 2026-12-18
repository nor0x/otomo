<script lang="ts">
	import { ChevronRight, File, Folder } from '@lucide/svelte';
	import { cn } from '#lib/utils.ts';
	import type { FileTreeNode } from '../files.ts';
	import Self from './file-tree.svelte';

	// The files of a code artifact as a tree; folders start open.

	let {
		nodes,
		selected,
		onselect,
		depth = 0
	}: {
		nodes: FileTreeNode[];
		selected: string;
		onselect: (path: string) => void;
		depth?: number;
	} = $props();

	let closed = $state<Record<string, boolean>>({});
</script>

<ul class="text-sm" role={depth === 0 ? 'tree' : 'group'}>
	{#each nodes as node (node.path)}
		<li role="treeitem" aria-selected={node.file ? node.path === selected : undefined}>
			{#if node.file}
				<button
					type="button"
					class={cn(
						'flex w-full items-center gap-1.5 rounded px-1.5 py-0.5 text-left hover:bg-muted',
						node.path === selected && 'bg-accent text-accent-foreground'
					)}
					style:padding-left="{depth * 0.75 + 0.375}rem"
					onclick={() => onselect(node.path)}
				>
					<File class="size-3.5 shrink-0 text-muted-foreground" />
					<span class="truncate font-mono text-xs">{node.name}</span>
				</button>
			{:else}
				<button
					type="button"
					class="flex w-full items-center gap-1.5 rounded px-1.5 py-0.5 text-left hover:bg-muted"
					style:padding-left="{depth * 0.75 + 0.375}rem"
					aria-expanded={!closed[node.path]}
					onclick={() => (closed[node.path] = !closed[node.path])}
				>
					<ChevronRight
						class={cn('size-3.5 shrink-0 transition-transform', !closed[node.path] && 'rotate-90')}
					/>
					<Folder class="size-3.5 shrink-0 text-muted-foreground" />
					<span class="truncate font-mono text-xs">{node.name}</span>
				</button>
				{#if !closed[node.path]}
					<Self nodes={node.children} {selected} {onselect} depth={depth + 1} />
				{/if}
			{/if}
		</li>
	{/each}
</ul>
