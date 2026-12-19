<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'Steps'>> = $props();

	const icons = { pending: '○', active: '◐', done: '●', error: '✕' };
</script>

<ol class="flex min-w-0 flex-col gap-2" data-ou="Steps">
	{#each props.items as item, index (index)}
		{@const status = item.props.status ?? 'pending'}
		<li class="flex gap-2 text-sm" aria-current={status === 'active' ? 'step' : undefined}>
			<span
				aria-hidden="true"
				class={[
					status === 'done' && 'text-primary',
					status === 'error' && 'text-destructive',
					status === 'pending' && 'text-muted-foreground'
				]}
			>
				{icons[status]}
			</span>
			<div>
				<p class={['font-medium', status === 'pending' && 'text-muted-foreground']}>
					{item.props.title}
				</p>
				{#if item.props.description}<p class="text-muted-foreground">
						{item.props.description}
					</p>{/if}
			</div>
		</li>
	{/each}
</ol>
