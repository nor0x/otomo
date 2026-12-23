<script lang="ts">
	import { ChevronDown, CircleCheck, Circle, LoaderCircle } from '@lucide/svelte';
	import type { Plan } from '#lib/api/threads.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	let { plan }: { plan: Plan } = $props();

	let open = $state(true);
	const done = $derived(plan.items.filter((i) => i.status === 'Done').length);
	const current = $derived(plan.items.find((i) => i.status === 'InProgress'));
</script>

<section
	class="rounded-lg border bg-surface/95 text-sm shadow-sm backdrop-blur"
	aria-label={t('chat.plan.title')}
	data-testid="plan"
>
	<button
		type="button"
		class="flex w-full items-center gap-2 px-3 py-2 text-left"
		aria-expanded={open}
		onclick={() => (open = !open)}
	>
		<span class="font-medium">{t('chat.plan.title')}</span>
		<span class="text-xs text-muted-foreground tabular-nums">
			{t('chat.plan.progress', { done, total: plan.items.length })}
		</span>
		{#if !open && current}
			<span class="min-w-0 flex-1 truncate text-xs text-muted-foreground">{current.text}</span>
		{:else}
			<span class="flex-1"></span>
		{/if}
		<ChevronDown class={cn('size-4 transition-transform', !open && '-rotate-90')} />
	</button>
	{#if open}
		<ol class="flex flex-col gap-1 border-t px-3 py-2">
			{#each plan.items as item, i (i)}
				<li class="flex items-start gap-2" data-status={item.status} data-testid="plan-item">
					{#if item.status === 'Done'}
						<CircleCheck class="mt-0.5 size-4 shrink-0 text-status-ok" />
					{:else if item.status === 'InProgress'}
						<LoaderCircle
							class="mt-0.5 size-4 shrink-0 animate-spin text-status-running motion-reduce:animate-none"
						/>
					{:else}
						<Circle class="mt-0.5 size-4 shrink-0 text-muted-foreground" />
					{/if}
					<span
						class={cn('min-w-0', item.status === 'Done' && 'text-muted-foreground line-through')}
					>
						{item.text}
					</span>
					<span class="sr-only">{t(`chat.plan.status.${item.status}`)}</span>
				</li>
			{/each}
		</ol>
	{/if}
</section>
