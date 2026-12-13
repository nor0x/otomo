<script lang="ts">
	import { Menu } from '@lucide/svelte';
	import { page } from '$app/state';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { isActive, tabItems } from './nav.ts';

	const itemClass =
		'flex flex-1 flex-col items-center gap-0.5 py-2 text-[11px] text-muted-foreground';
</script>

<nav
	aria-label={t('nav.main')}
	data-testid="bottom-tabs"
	class="flex border-t bg-surface pb-[env(safe-area-inset-bottom)] sm:hidden"
>
	{#each tabItems as item (item.href)}
		{@const active = isActive(item.href, page.url.pathname)}
		<a
			href={item.href}
			aria-current={active ? 'page' : undefined}
			class={cn(itemClass, active && 'text-primary')}
		>
			<span class="relative">
				<item.icon class="size-5" />
				{#if item.href === '/inbox' && inbox.pending > 0}
					<span
						class="absolute -top-1 -right-2 rounded-full bg-primary px-1 text-[10px] leading-4 font-medium text-primary-foreground"
						aria-label={t('inbox.badge', { count: inbox.pending })}
					>
						{inbox.pending}
					</span>
				{/if}
			</span>
			{t(item.label)}
		</a>
	{/each}
	<button type="button" class={itemClass} onclick={() => (shell.navOpen = true)}>
		<Menu class="size-5" />
		{t('nav.more')}
	</button>
</nav>
