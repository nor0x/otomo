<script lang="ts">
	import { toast } from 'svelte-sonner';
	import Card from '#lib/components/ui/card.svelte';
	import { preferences, type ChatPreferences } from '#lib/state/preferences.svelte.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Settings → Chat (spec 20 §6.1): how the composer sends, how reasoning and tool calls show, and which panel opens.
	// Each choice saves at once to the chat preference and shows in all open clients.

	const segment = 'rounded-md border px-3 py-1.5 text-sm transition-colors';
	const selected = 'border-primary bg-accent text-accent-foreground';

	const c = $derived(preferences.chat);

	type Choice<K extends keyof ChatPreferences> = {
		key: K;
		label: MessageKey;
		help?: MessageKey;
		options: { value: ChatPreferences[K]; label: MessageKey }[];
	};

	const choices = [
		{
			key: 'enterToSend',
			label: 'settings.chat.enterToSend',
			help: 'settings.chat.enterToSend.help',
			options: [
				{ value: true, label: 'settings.chat.enterToSend.enter' },
				{ value: false, label: 'settings.chat.enterToSend.modEnter' }
			]
		} satisfies Choice<'enterToSend'>,
		{
			key: 'defaultSubmitMode',
			label: 'settings.chat.submitMode',
			help: 'settings.chat.submitMode.help',
			options: [
				{ value: 'steer', label: 'settings.chat.submitMode.steer' },
				{ value: 'queue', label: 'settings.chat.submitMode.queue' }
			]
		} satisfies Choice<'defaultSubmitMode'>,
		{
			key: 'showReasoning',
			label: 'settings.chat.reasoning',
			options: [
				{ value: 'collapsed', label: 'settings.chat.reasoning.collapsed' },
				{ value: 'expanded', label: 'settings.chat.reasoning.expanded' },
				{ value: 'hidden', label: 'settings.chat.reasoning.hidden' }
			]
		} satisfies Choice<'showReasoning'>,
		{
			key: 'toolCards',
			label: 'settings.chat.toolCards',
			options: [
				{ value: 'compact', label: 'settings.chat.toolCards.compact' },
				{ value: 'detailed', label: 'settings.chat.toolCards.detailed' }
			]
		} satisfies Choice<'toolCards'>,
		{
			key: 'rightPanelDefault',
			label: 'settings.chat.panel',
			help: 'settings.chat.panel.help',
			options: [
				{ value: 'none', label: 'settings.chat.panel.none' },
				{ value: 'artifacts', label: 'settings.chat.panel.artifacts' }
			]
		} satisfies Choice<'rightPanelDefault'>
	];

	function save(change: Partial<ChatPreferences>) {
		preferences.updateChat(change).then(
			() => toast.success(t('settings.saved'), { id: 'chat-saved' }),
			() => toast.error(preferences.chatDoc.error ?? t('settings.saveFailed'))
		);
	}
</script>

<Card class="flex flex-col gap-6 p-5" data-testid="chat-settings">
	<h2 class="text-base font-semibold">{t('settings.chat')}</h2>
	{#each choices as choice (choice.key)}
		<fieldset class="flex flex-col gap-2">
			<legend class="mb-2 text-sm font-medium">{t(choice.label)}</legend>
			<div class="flex flex-wrap gap-2">
				{#each choice.options as option (String(option.value))}
					<button
						type="button"
						class={cn(segment, c[choice.key] === option.value && selected)}
						aria-pressed={c[choice.key] === option.value}
						data-testid="chat-{choice.key}-{String(option.value)}"
						onclick={() => save({ [choice.key]: option.value })}
					>
						{t(option.label)}
					</button>
				{/each}
			</div>
			{#if choice.help}<p class="text-xs text-muted-foreground">{t(choice.help)}</p>{/if}
		</fieldset>
	{/each}
</Card>
