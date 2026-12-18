<script lang="ts">
	import { page } from '$app/state';
	import ThreadList from '#lib/components/chat/thread-list.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { LayoutProps } from './$types';

	// The agent's chats: the thread list beside the chat on desktop, a sheet below 1024 px (spec 19 §6.3).

	let { children }: LayoutProps = $props();

	const agentId = $derived(page.params.id ?? '');
	const threadId = $derived(page.params.threadId ?? null);
</script>

<div class="flex h-full min-h-0">
	<aside class="hidden w-64 shrink-0 border-r lg:block">
		<ThreadList {agentId} activeThreadId={threadId} />
	</aside>
	<div class="min-w-0 flex-1">{@render children()}</div>
</div>

<Dialog bind:open={shell.threadListOpen} side="left" title={t('chat.threads.title')}>
	<ThreadList
		{agentId}
		activeThreadId={threadId}
		onnavigate={() => (shell.threadListOpen = false)}
	/>
</Dialog>
