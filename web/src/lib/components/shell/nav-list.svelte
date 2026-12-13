<script lang="ts">
	import { page } from '$app/state';
	import { inbox } from '#lib/state/inbox.svelte.ts';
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
				<span class="flex-1">{t(item.label)}</span>
				{#if item.href === '/inbox' && inbox.pending > 0}
					<span
						class="rounded-full bg-primary px-1.5 text-xs leading-5 font-medium text-primary-foreground"
						data-testid="inbox-badge"
						aria-label={t('inbox.badge', { count: inbox.pending })}
					>
						{inbox.pending}
					</span>
				{/if}
			</a>
		</li>
	{/each}
</ul>
