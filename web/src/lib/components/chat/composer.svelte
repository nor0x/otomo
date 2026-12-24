<script lang="ts">
	import { onMount, tick } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import {
		ArrowUp,
		ChevronDown,
		ListEnd,
		LoaderCircle,
		Paperclip,
		Reply,
		Square,
		TriangleAlert,
		X
	} from '@lucide/svelte';
	import type { SubmissionMode } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import {
		addressMentions,
		ignoreReason,
		ignoredText,
		recipientText,
		type IgnoreReason,
		type MentionCandidate
	} from '#lib/mentions/mentions.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import { getBridge } from '#lib/native/index.ts';
	import type { DictationState } from '#lib/speech/recorder.ts';
	import { speechStatus } from '#lib/speech/speech-status.svelte.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import { sendsOnKey } from './send-key.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import type { AttachmentQueue } from './attachments.svelte.ts';
	import {
		exactCommand,
		expandTemplate,
		findTrigger,
		menuOptions,
		replaceRange,
		today,
		userCommandOf,
		type ComposerAgent,
		type MenuOption,
		type SlashCommand,
		type Trigger,
		type UserCommand
	} from './composer-menu.ts';
	import DictationButton from './dictation-button.svelte';
	import { formatBytes } from './format.ts';

	// The message box (spec 19 §6.3): attachments by button, drop and paste; `/` commands; `@` agent picker;
	// Enter sends (steers while a run is active, or queues from the menu), Shift+Enter adds a line, Esc stops.
	// The chat preference (spec 20) can make Ctrl/Cmd+Enter send instead, and queue the default while a run is active.
	// With a `host`, `@slug` brings other agents in (spec 23 §7.6): a recipient line says who answers, ignored mentions
	// are listed with their reason, and a message only for guests is sent without steering or queueing the host.
	// With voice input on (spec 29 §6.6), a microphone button left of Send puts a transcript at the caret.
	// On phones the empty box is one row, with Stop in place of Send while something runs; focus or content opens it:
	// the text takes the full width and the buttons move to a row below.

	let {
		text = $bindable(''),
		running = false,
		disabled = false,
		placeholder,
		attachments,
		agents = [],
		commands = [],
		agentName = '',
		host = null,
		busy = new Set<string>(),
		replyTo = null,
		stoppable = running,
		onsend,
		onstop,
		oncommand
	}: {
		/** What is in the box; the chat keeps it as the thread's draft. */
		text?: string;
		running?: boolean;
		disabled?: boolean;
		placeholder?: string;
		attachments: AttachmentQueue;
		agents?: ComposerAgent[];
		/** The user's own commands for this chat (spec 20 §6.3). */
		commands?: UserCommand[];
		/** For `{{agent.name}}` in command templates. */
		agentName?: string;
		/** The thread's agent: mentions are previewed against it (spec 23 §6.4). */
		host?: (MentionCandidate & { name: string }) | null;
		/** Guests still answering in this thread. */
		busy?: ReadonlySet<string>;
		/** The guest who answered last: a "Reply to @slug" chip. */
		replyTo?: { slug: string; name: string } | null;
		/** Stop (and Esc) stop something: the host's run or a guest turn. */
		stoppable?: boolean;
		onsend: (message: {
			text: string;
			mode: SubmissionMode;
			attachments: string[];
		}) => Promise<boolean>;
		onstop?: () => void;
		oncommand: (command: SlashCommand) => void;
	} = $props();

	let caret = $state(0);
	let sending = $state(false);
	let textarea = $state<HTMLTextAreaElement>();
	let active = $state(0);
	/** The text at which the user closed the menu with Esc; it stays closed until the text changes. */
	let dismissed = $state<string | null>(null);
	let dictation = $state<DictationState>('idle');

	const phone = new MediaQuery('max-width: 639.98px');
	let form = $state<HTMLFormElement>();
	/** The user is in the box (phones): it stays open while empty. */
	let opened = $state(false);
	/** A button of the box is being pressed. iOS does not focus buttons, so the blur alone looks like leaving. */
	let pressing = false;
	const compact = $derived(!opened && text.length === 0 && attachments.items.length === 0);
	const showStop = $derived(stoppable && !!onstop);
	/** Phones: the closed box shows Stop where Send would be. */
	const sendHidden = $derived(compact && showStop);

	const menuTrigger = $derived<Trigger | null>(findTrigger(text, caret));
	const options = $derived<MenuOption[]>(
		dismissed === text ? [] : menuOptions(menuTrigger, agents, commands)
	);
	const menuOpen = $derived(options.length > 0);

	/** An agent as the mention preview sees it; a field the list lacks counts as allowed. */
	const candidate = (agent: ComposerAgent): MentionCandidate => ({
		id: agent.id,
		slug: agent.slug,
		name: agent.name,
		enabled: agent.enabled ?? true,
		archivedAt: agent.archivedAt ?? null,
		harnessKind: agent.harnessKind ?? 'Native'
	});
	const addressing = $derived(
		host ? addressMentions(text, agents.map(candidate), host, busy) : null
	);
	const guestsOnly = $derived(
		!!addressing && addressing.guests.length > 0 && !addressing.hostAddressed
	);
	const recipients = $derived(
		addressing && host
			? recipientText(
					addressing.guests.map((g) => g.name),
					host.name,
					addressing.hostAddressed
				)
			: null
	);
	const guestFaces = $derived(
		(addressing?.guests ?? []).flatMap((g) => agents.find((a) => a.id === g.id) ?? [])
	);
	/** Why the picker cannot mention an agent here, or null. */
	function pickerReason(agent: ComposerAgent): IgnoreReason | null {
		if (!host || agent.id === host.id) return null;
		return ignoreReason(candidate(agent), host, busy);
	}
	const defaultMode = $derived<SubmissionMode>(
		preferences.chat.defaultSubmitMode === 'queue' ? 'Queue' : 'Steer'
	);
	const otherMode = $derived<SubmissionMode>(defaultMode === 'Queue' ? 'Steer' : 'Queue');
	const canSend = $derived(
		!disabled &&
			!sending &&
			!attachments.uploading &&
			dictation === 'idle' &&
			(text.trim().length > 0 || attachments.fileIds.length > 0)
	);

	$effect(() => {
		void options.length;
		active = 0;
	});

	onMount(() => {
		// On a phone the box starts closed, so the conversation gets the space.
		if (!phone.current) textarea?.focus();
		void speechStatus.ensure();
	});

	/** Closes the open box once the tap that left it is over, so nothing moves under the finger. */
	function closeSoon() {
		setTimeout(() => {
			if (!pressing && !form?.contains(document.activeElement)) opened = false;
		}, 200);
	}

	function onpointerdown(event: PointerEvent) {
		const button = event.target instanceof Element ? event.target.closest('button') : null;
		pressing = !!button && !!form?.contains(button);
	}

	function onpointerup(event: PointerEvent) {
		if (pressing) setTimeout(() => (pressing = false), 200);
		else if (opened && !(event.target instanceof Node && form?.contains(event.target))) closeSoon();
	}

	function syncCaret() {
		caret = textarea?.selectionStart ?? text.length;
	}

	async function send(mode: SubmissionMode = defaultMode) {
		const command = exactCommand(text);
		if (command && attachments.items.length === 0) {
			text = '';
			oncommand(command);
			return;
		}
		if (!canSend) return;
		// A user command sends its template, filled with the text after it.
		const user = userCommandOf(text, commands);
		const message = user
			? expandTemplate(user.command.promptTemplate, {
					input: user.input,
					date: today(),
					agentName
				})
			: text.trim();
		sending = true;
		// The box stays editable while the message is on its way: text typed meanwhile is kept.
		const sent = text;
		try {
			const ok = await onsend({ text: message, mode, attachments: attachments.fileIds });
			if (ok) {
				if (text === sent) text = '';
				attachments.clear();
			}
		} finally {
			sending = false;
			if (phone.current && !text) {
				// Sent: put the keyboard away and close the box to show the answer.
				if (form?.contains(document.activeElement)) (document.activeElement as HTMLElement).blur();
				opened = false;
			} else textarea?.focus();
		}
	}

	async function choose(index: number) {
		const option = options[index];
		if (!option || !menuTrigger) return;
		if (option.kind === 'agent' && pickerReason(option.agent)) return;
		if (option.kind === 'command') {
			text = '';
			oncommand(option.command);
			return;
		}
		const next =
			option.kind === 'user'
				? replaceRange(text, menuTrigger.start, menuTrigger.end, `/${option.command.name} `)
				: replaceRange(text, menuTrigger.start, menuTrigger.end, `@${option.agent.slug} `);
		text = next.text;
		await tick();
		textarea?.setSelectionRange(next.caret, next.caret);
		caret = next.caret;
		textarea?.focus();
	}

	function onkeydown(event: KeyboardEvent) {
		if (menuOpen) {
			if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
				event.preventDefault();
				const step = event.key === 'ArrowDown' ? 1 : -1;
				active = (active + step + options.length) % options.length;
				return;
			}
			if ((event.key === 'Enter' && !event.shiftKey) || event.key === 'Tab') {
				event.preventDefault();
				void choose(active);
				return;
			}
			if (event.key === 'Escape') {
				event.preventDefault();
				dismissed = text;
				return;
			}
		}
		if (sendsOnKey(event, preferences.chat.enterToSend)) {
			event.preventDefault();
			void send();
		} else if (event.key === 'Escape' && stoppable && onstop) {
			event.preventDefault();
			onstop();
		}
	}

	/** Fills an empty box with text the user then sends or edits (the home `compose` intent, spec 26 §6.6). */
	export async function prefill(value: string) {
		if (text.trim()) return;
		text = value;
		await tick();
		textarea?.focus();
	}

	/** Focuses the box, which also opens it on phones; for text the chat put into the draft. */
	export async function focus() {
		await tick();
		textarea?.focus();
	}

	/** Puts `@` (or `@slug `) at the caret and focuses the box; Invite and the reply chip use it. */
	export async function insertMention(slug = '') {
		const at = textarea?.selectionStart ?? text.length;
		const before = text.slice(0, at);
		const insert = `${before && !/\s$/.test(before) ? ' ' : ''}@${slug}${slug ? ' ' : ''}`;
		const next = replaceRange(text, at, textarea?.selectionEnd ?? at, insert);
		text = next.text;
		dismissed = null;
		await tick();
		textarea?.focus();
		textarea?.setSelectionRange(next.caret, next.caret);
		caret = next.caret;
	}

	/** Puts a transcript at the caret (replacing a selection), with a space on each side where words would touch. */
	async function insertTranscript(value: string) {
		const start = textarea?.selectionStart ?? text.length;
		const end = textarea?.selectionEnd ?? start;
		const before = text.slice(0, start);
		const after = text.slice(end);
		const insert = `${before && !/\s$/.test(before) ? ' ' : ''}${value}${after && !/^\s/.test(after) ? ' ' : ''}`;
		const next = replaceRange(text, start, end, insert);
		text = next.text;
		await tick();
		textarea?.focus();
		textarea?.setSelectionRange(next.caret, next.caret);
		caret = next.caret;
	}

	function onpaste(event: ClipboardEvent) {
		const files = Array.from(event.clipboardData?.files ?? []);
		if (!files.length) return;
		attachments.add(files);
		// Keep pasted text; an image alone should not also paste its file name.
		if (!event.clipboardData?.getData('text/plain')) event.preventDefault();
	}

	function pickFiles() {
		attachments.track(
			getBridge().pickAndUploadFiles({ multiple: true }),
			t('chat.attachments.uploading')
		);
	}
</script>

<svelte:window {onpointerdown} {onpointerup} onpointercancel={onpointerup} />

<form
	bind:this={form}
	class="mx-auto w-full max-w-(--chat-width) px-4 pb-[max(1rem,env(safe-area-inset-bottom))]"
	onsubmit={(event) => {
		event.preventDefault();
		void send();
	}}
	onfocusout={closeSoon}
	data-testid="composer"
	data-compact={compact}
>
	<div class="relative">
		{#if menuOpen}
			<ul
				id="composer-menu"
				role="listbox"
				aria-label={menuTrigger?.kind === 'slash' ? t('chat.command.menu') : t('chat.mention.menu')}
				class="absolute inset-x-0 bottom-full z-20 mb-2 max-h-72 overflow-y-auto rounded-lg border bg-surface p-1 text-sm shadow-lg"
				data-testid="composer-menu"
			>
				{#each options as option, index (option.key)}
					<li
						id="composer-option-{index}"
						role="option"
						aria-selected={index === active}
						aria-disabled={option.kind === 'agent' && !!pickerReason(option.agent)}
						class={cn(
							'flex cursor-default items-center gap-3 rounded-md px-2 py-1.5',
							index === active && 'bg-muted'
						)}
						onmousedown={(event) => {
							event.preventDefault(); // keep the focus in the textarea
							void choose(index);
						}}
						onmousemove={() => (active = index)}
					>
						{#if option.kind === 'command'}
							<span class="font-mono font-medium">/{option.command.name}</span>
							<span class="min-w-0 flex-1 truncate text-muted-foreground">
								{t(option.command.description)}
							</span>
						{:else if option.kind === 'user'}
							<span class="font-mono font-medium">/{option.command.name}</span>
							<span class="min-w-0 flex-1 truncate text-muted-foreground">
								{option.command.description}
							</span>
							<span class="text-xs text-muted-foreground">{t('chat.command.custom')}</span>
						{:else}
							{@const reason = pickerReason(option.agent)}
							<AgentAvatar
								seed={option.agent.appearance.avatarSeed}
								agentId={option.agent.id}
								size={28}
								mode="static"
								class={cn(reason && 'opacity-50')}
							/>
							<span class={cn('flex min-w-0 flex-1 flex-col', reason && 'opacity-60')}>
								<span class="flex min-w-0 items-baseline gap-2">
									<span class="truncate font-medium">{option.agent.name}</span>
									<span class="truncate text-xs text-muted-foreground">@{option.agent.slug}</span>
								</span>
								<span class="truncate text-xs text-muted-foreground">
									{reason ? t(`chat.mention.reason.${reason}`) : (option.agent.description ?? '')}
								</span>
							</span>
							{#if option.agent.status && !reason}<AgentStatus status={option.agent.status} />{/if}
						{/if}
					</li>
				{/each}
			</ul>
		{/if}

		{#if replyTo && !text.includes(`@${replyTo.slug}`)}
			<button
				type="button"
				class="mb-2 flex w-fit items-center gap-1 rounded-full border bg-surface px-2.5 py-1 text-xs hover:bg-muted"
				data-testid="reply-chip"
				onclick={() => void insertMention(replyTo.slug)}
			>
				<Reply class="size-3.5" />{t('chat.mention.reply', { slug: replyTo.slug })}
			</button>
		{/if}
		<div
			class="flex flex-col gap-2 rounded-2xl border bg-surface p-2 shadow-sm focus-within:ring-2 focus-within:ring-ring"
		>
			{#if recipients}
				<p
					class="flex items-center gap-1.5 px-1 text-xs text-muted-foreground"
					data-testid="recipients"
				>
					<span class="flex -space-x-1">
						{#each guestFaces as face (face.id)}
							<AgentAvatar
								seed={face.appearance.avatarSeed}
								agentId={face.id}
								size={16}
								mode="static"
								class="rounded-full ring-1 ring-surface"
							/>
						{/each}
					</span>
					<span class="min-w-0 truncate">{recipients}</span>
				</p>
			{/if}
			{#if addressing?.ignored.length}
				<ul class="flex flex-col gap-0.5 px-1 text-xs" data-testid="ignored-mentions">
					{#each addressing.ignored as mention (mention.slug)}
						{@const parts = ignoredText(mention).split(`@${mention.slug}`)}
						<!-- prettier-ignore -->
						<li class="text-muted-foreground" data-reason={mention.reason}>{#each parts as part, i (i)}{#if i > 0}<span class="font-medium text-foreground underline decoration-amber-500 decoration-wavy underline-offset-2">@{mention.slug}</span>{/if}{part}{/each}</li>
					{/each}
				</ul>
			{/if}
			{#if attachments.items.length}
				<ul class="flex flex-wrap gap-2 px-1 pt-1" aria-label={t('chat.attachments.label')}>
					{#each attachments.items as item (item.key)}
						<li
							class={cn(
								'relative flex max-w-60 items-center gap-1.5 overflow-hidden rounded-md border py-1 pr-1 pl-2 text-xs',
								item.status === 'error' && 'border-destructive/50 text-destructive'
							)}
							data-testid="attachment"
							data-status={item.status}
						>
							{#if item.status === 'uploading'}
								<LoaderCircle class="size-3.5 shrink-0 animate-spin motion-reduce:animate-none" />
							{:else if item.status === 'error'}
								<TriangleAlert class="size-3.5 shrink-0" />
							{:else}
								<Paperclip class="size-3.5 shrink-0" />
							{/if}
							<span class="truncate" title={item.error ?? item.name}>{item.name}</span>
							{#if item.sizeBytes}
								<span class="shrink-0 text-muted-foreground">{formatBytes(item.sizeBytes)}</span>
							{/if}
							<button
								type="button"
								class="shrink-0 rounded p-0.5 hover:bg-muted"
								aria-label={t('chat.attachments.remove', { name: item.name })}
								onclick={() => attachments.remove(item.key)}
							>
								<X class="size-3.5" />
							</button>
							{#if item.status === 'uploading' && item.progress !== null}
								<span
									class="absolute bottom-0 left-0 h-0.5 bg-primary transition-[width]"
									style:width="{Math.round(item.progress * 100)}%"
									role="progressbar"
									aria-label={t('chat.attachments.progress', { name: item.name })}
									aria-valuenow={Math.round(item.progress * 100)}
									aria-valuemin={0}
									aria-valuemax={100}
								></span>
							{/if}
						</li>
					{/each}
				</ul>
			{/if}

			<div class={cn('flex items-end gap-2 max-sm:gap-1', !compact && 'max-sm:flex-wrap')}>
				<Button
					variant="ghost"
					size="icon"
					class="rounded-full text-muted-foreground max-sm:size-11"
					aria-label={t('chat.attachments.add')}
					title={t('chat.attachments.add')}
					{disabled}
					onclick={pickFiles}
				>
					<Paperclip />
				</Button>
				<textarea
					bind:this={textarea}
					bind:value={text}
					{onkeydown}
					{onpaste}
					oninput={syncCaret}
					onclick={syncCaret}
					onfocus={() => (opened = true)}
					onkeyup={(event) => {
						if (event.key.startsWith('Arrow') && !menuOpen) syncCaret();
					}}
					rows="1"
					role="combobox"
					aria-expanded={menuOpen}
					aria-controls={menuOpen ? 'composer-menu' : undefined}
					aria-activedescendant={menuOpen ? `composer-option-${active}` : undefined}
					aria-autocomplete="list"
					aria-label={t('chat.composer.label')}
					placeholder={placeholder ??
						t(phone.current ? 'chat.composer.placeholderShort' : 'chat.composer.placeholder')}
					class={cn(
						'[field-sizing:content] max-h-60 min-h-9 flex-1 resize-none bg-transparent px-1 py-1.5 text-base outline-none max-sm:min-h-11 max-sm:min-w-0 max-sm:py-2.5 max-sm:placeholder:truncate sm:text-sm',
						!compact && 'max-sm:order-first max-sm:basis-full'
					)}
					{disabled}></textarea>
				{#if speechStatus.ready}
					<DictationButton
						class="max-sm:[&>button]:size-11"
						{disabled}
						maxSeconds={speechStatus.settings?.maxAudioSeconds}
						oninsert={(value: string) => void insertTranscript(value)}
						onstate={(state: DictationState) => (dictation = state)}
						onerror={(error: unknown) => speechStatus.noteError(error)}
					/>
				{/if}
				{#if showStop}
					<Button
						variant="outline"
						size="icon"
						class="rounded-full max-sm:ml-auto max-sm:size-11"
						aria-label={t('chat.composer.stop')}
						title={t('chat.composer.stop')}
						onclick={onstop}
					>
						<Square class="fill-current" />
					</Button>
				{/if}
				{#if running && guestsOnly}
					<Button
						type="submit"
						class={cn(
							'max-w-48 rounded-full max-sm:size-11 max-sm:p-0',
							sendHidden && 'max-sm:hidden'
						)}
						disabled={!canSend}
						data-testid="composer-submit"
					>
						<ArrowUp class="sm:hidden" />
						<span class="truncate max-sm:sr-only">
							{t('chat.mention.sendTo', {
								guests: (addressing?.guests ?? []).map((g) => g.name).join(', ')
							})}
						</span>
					</Button>
				{:else if running}
					<div class={cn('flex', sendHidden && 'max-sm:hidden')}>
						<Button
							type="submit"
							class="rounded-l-full rounded-r-none pr-3 max-sm:size-11 max-sm:p-0"
							disabled={!canSend}
							data-testid="composer-submit"
						>
							{#if defaultMode === 'Queue'}
								<ListEnd class="sm:hidden" />
							{:else}
								<ArrowUp class="sm:hidden" />
							{/if}
							<span class="max-sm:sr-only">
								{defaultMode === 'Queue'
									? t('chat.composer.queueButton')
									: t('chat.composer.steer')}
							</span>
						</Button>
						<Menu
							side="top"
							items={[
								{
									label:
										otherMode === 'Queue'
											? t('chat.composer.queue')
											: t('chat.composer.steerInstead'),
									icon: ListEnd,
									disabled: !canSend,
									onselect: () => void send(otherMode)
								}
							]}
						>
							{#snippet trigger({ props })}
								<Button
									{...props}
									class="rounded-l-none rounded-r-full border-l border-primary-foreground/20 px-2 max-sm:size-11 max-sm:p-0"
									aria-label={t('chat.composer.sendOptions')}
								>
									<ChevronDown />
								</Button>
							{/snippet}
						</Menu>
					</div>
				{:else}
					<Button
						type="submit"
						size="icon"
						class={cn(
							'rounded-full max-sm:size-11',
							showStop ? sendHidden && 'max-sm:hidden' : 'max-sm:ml-auto'
						)}
						disabled={!canSend}
						aria-label={t('chat.composer.send')}
					>
						<ArrowUp />
					</Button>
				{/if}
			</div>
		</div>
	</div>
</form>
