<script lang="ts">
	import { ChevronRight, MessagesSquare } from '@lucide/svelte';
	import type { MentionContextPayload } from '#lib/api/threads.ts';
	import { t } from '#lib/i18n/t.ts';

	// In a guest thread: the host conversation the guest was brought into (spec 23 §6.5), folded by default.

	let { payload }: { payload: MentionContextPayload } = $props();
</script>

<details class="group rounded-lg border bg-surface text-sm" data-testid="mention-context">
	<summary class="flex cursor-pointer list-none items-center gap-2 px-3 py-2 text-muted-foreground">
		<MessagesSquare class="size-4 shrink-0" />
		<span class="min-w-0 flex-1 truncate">
			{t('chat.guest.context', { host: payload.hostName, title: payload.hostThreadTitle })}
		</span>
		<ChevronRight class="size-4 shrink-0 transition-transform group-open:rotate-90" />
	</summary>
	<div class="border-t px-3 py-2">
		<pre class="font-sans text-xs whitespace-pre-wrap text-muted-foreground">{payload.text}</pre>
		<a
			href="/agents/{payload.hostAgentId}/threads/{payload.hostThreadId}"
			class="mt-2 inline-block text-xs font-medium hover:underline"
		>
			{t('chat.guest.openHost', { host: payload.hostName })}
		</a>
	</div>
</details>
