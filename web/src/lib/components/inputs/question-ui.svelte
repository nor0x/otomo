<script lang="ts">
	import { onMount } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { goto } from '$app/navigation';
	import type { QuestionResponse } from '#lib/api/inputs.ts';
	import ExternalLinkDialog from '#lib/components/home-surface/external-link-dialog.svelte';
	import { setComposeDraft } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { OpenUiAction } from '#lib/openui/actions.ts';
	import { ChatActionRunner, getChatActions, type ChatUiHost } from '#lib/openui/chat-actions.ts';
	import { loadOpenUiBlock, openUiBlock } from '#lib/openui/embed.ts';

	// The UI of a question (spec 27 §5.5, §6.3): `@ToAssistant` answers the question; `@Compose` fills the thread's
	// composer (in the chat directly, from the inbox by opening the thread); the other actions work as in a message.

	let {
		requestId,
		program,
		disabled = false,
		agentId = null,
		threadId = null,
		onanswer
	}: {
		requestId: string;
		program: string;
		/** The answer is on its way or given: controls are disabled. */
		disabled?: boolean;
		agentId?: string | null;
		threadId?: string | null;
		/** Answers the question; resolves to whether it was accepted. */
		onanswer: (response: QuestionResponse) => Promise<boolean>;
	} = $props();

	let externalUrl = $state<string | null>(null);
	let ready = $state(!!openUiBlock());
	const Block = $derived(ready ? openUiBlock() : null);
	onMount(() => {
		if (!ready) void loadOpenUiBlock().then(() => (ready = true));
	});

	const chat = getChatActions();
	const host: ChatUiHost = {
		agentId: () => agentId ?? chat?.agentId ?? '',
		send: (message, action) =>
			onanswer({
				ui: {
					label: action.label,
					message,
					formName: action.formName ?? null,
					formState: action.formState ?? null,
					context: action.context ?? null
				}
			}),
		compose(text) {
			if (chat) chat.compose(text);
			else if (agentId && threadId) {
				setComposeDraft(agentId, text, threadId);
				void goto(`/agents/${agentId}/threads/${threadId}`);
			}
		},
		openUrl: (url) => (externalUrl = url),
		copy: (text) =>
			toast(t('openui.copyTitle'), {
				description: text.length > 120 ? `${text.slice(0, 120)}…` : text,
				action: {
					label: t('home.intent.copy'),
					onClick: () => void navigator.clipboard.writeText(text)
				}
			}),
		goto: (path) => void goto(path),
		refuse: (reason) => console.warn(`[openui] action refused: ${reason}`)
	};
	const runner = new ChatActionRunner(host);
</script>

<div data-testid="question-ui" class={disabled ? 'pointer-events-none opacity-60' : undefined}>
	{#if Block}
		<Block
			source={program}
			surface="question"
			stateKey={`question.${requestId}`}
			onaction={(action: OpenUiAction) => void runner.run(0, 0, action)}
		/>
	{:else}
		<p class="text-sm text-muted-foreground">{t('openui.loading')}</p>
	{/if}
</div>
<ExternalLinkDialog bind:url={externalUrl} />
