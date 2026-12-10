<script lang="ts">
	import { page } from '$app/state';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { isActive, navItems } from './nav.ts';

	let { onnavigate }: { onnavigate?: () => void } = $props();
</script>

<ul class="flex flex-col gap-0.5">
	{#each navItems as item (item.href)}
		{@const active = isActive(item.href, page.url.pathname)}
		<li>
			<a
				href={item.href}
				onclick={onnavigate}
				aria-current={active ? 'page' : undefined}
				class={cn(
					'flex items-center gap-3 rounded-md px-3 py-[calc(var(--spacing-density)*2)] text-sm text-muted-foreground transition-colors hover:bg-muted hover:text-foreground',
					active && 'bg-accent font-medium text-accent-foreground hover:bg-accent'
				)}
			>
				<item.icon class="size-4 shrink-0" />
				{t(item.label)}
			</a>
		</li>
	{/each}
</ul>
