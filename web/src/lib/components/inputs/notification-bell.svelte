<script lang="ts">
	import { Popover } from 'bits-ui';
	import { goto } from '$app/navigation';
	import { Bell, CheckCheck } from '@lucide/svelte';
	import type { Notification } from '#lib/api/inputs.ts';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { cn } from '#lib/utils.ts';

	/** The notification center (spec 15 §7): the latest notifications, mark read, click → route. */
	let { class: className }: { class?: string } = $props();

	let open = $state(false);

	async function select(notification: Notification) {
		open = false;
		void inbox.markRead(notification.id).catch(() => {});
		// Routes come from the server and are app paths; anything else stays on the page.
		if (notification.route.startsWith('/') && !notification.route.startsWith('//'))
			await goto(notification.route);
	}
</script>

<Popover.Root bind:open>
	<Popover.Trigger
		class={cn(
			'relative rounded-md p-1.5 text-muted-foreground hover:bg-muted hover:text-foreground',
			className
		)}
		aria-label={inbox.unread
			? t('notifications.openUnread', { count: inbox.unread })
			: t('notifications.open')}
		data-testid="notification-bell"
	>
		<Bell class="size-4" />
		{#if inbox.unread > 0}
			<span
				class="absolute top-0.5 right-0.5 size-2 rounded-full bg-primary"
				data-testid="notification-dot"
			></span>
		{/if}
	</Popover.Trigger>
	<Popover.Portal>
		<Popover.Content
			align="start"
			sideOffset={6}
			class="z-50 flex max-h-[70vh] w-80 max-w-[calc(100vw-1rem)] flex-col rounded-lg border bg-surface text-sm shadow-lg"
			data-testid="notification-center"
		>
			<div class="flex items-center justify-between border-b px-3 py-2">
				<h2 class="font-semibold">{t('notifications.title')}</h2>
				<button
					type="button"
					class="inline-flex items-center gap-1 rounded-md px-2 py-1 text-xs text-muted-foreground hover:bg-muted disabled:opacity-50"
					disabled={inbox.unread === 0}
					onclick={() => void inbox.markAllRead().catch(() => {})}
				>
					<CheckCheck class="size-3.5" />{t('notifications.markAllRead')}
				</button>
			</div>
			{#if inbox.notifications.length === 0}
				<p class="px-3 py-6 text-center text-muted-foreground">{t('notifications.empty')}</p>
			{:else}
				<ul class="overflow-y-auto py-1">
					{#each inbox.notifications as notification (notification.id)}
						<li>
							<button
								type="button"
								class="flex w-full items-start gap-2 px-3 py-2 text-left hover:bg-muted"
								data-testid="notification"
								data-read={notification.readAt ? 'true' : 'false'}
								onclick={() => select(notification)}
							>
								<span
									class={cn(
										'mt-1.5 size-2 shrink-0 rounded-full',
										notification.readAt ? 'bg-transparent' : 'bg-primary'
									)}
								></span>
								<span class="min-w-0 flex-1">
									<span class={cn('block truncate', !notification.readAt && 'font-medium')}>
										{notification.title}
									</span>
									<span class="block truncate text-xs text-muted-foreground">
										{notification.body}
									</span>
								</span>
								<span class="shrink-0 text-xs text-muted-foreground">
									{ago(notification.createdAt)}
								</span>
							</button>
						</li>
					{/each}
				</ul>
			{/if}
		</Popover.Content>
	</Popover.Portal>
</Popover.Root>
