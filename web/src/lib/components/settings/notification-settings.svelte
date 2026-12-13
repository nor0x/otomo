<script lang="ts">
	import { onMount } from 'svelte';
	import { BellRing, Plus, Send, Trash2 } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		deletePushSubscription,
		getNotificationSettings,
		notificationKinds,
		registerPushSubscription,
		saveNotificationSettings,
		testNotifications,
		vapidPublicKey,
		type ChannelResult,
		type NotificationChannelInput,
		type NotificationChannelKind,
		type NotificationSettings
	} from '#lib/api/inputs.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { getBridge, type PushState } from '#lib/native/index.ts';
	import { t } from '#lib/i18n/t.ts';

	// Settings → Notifications (spec 15 §7): Web Push for this device, per-event toggles, webhook channels.
	// Channel URLs and tokens are write-only: the server returns hints, and an empty field keeps the stored value.

	interface ChannelDraft {
		key: string;
		id: string | null;
		name: string;
		kind: NotificationChannelKind;
		enabled: boolean;
		url: string;
		token: string;
		clearToken: boolean;
		chatId: string;
		urlHint: string | null;
		hasUrl: boolean;
		hasToken: boolean;
	}

	const subscriptionKey = 'otomo.pushSubscriptionId';
	const kinds: NotificationChannelKind[] = ['Ntfy', 'Gotify', 'Telegram', 'Webhook'];

	let settings = $state<NotificationSettings | null>(null);
	let etag = '';
	let events = $state<Record<string, boolean>>({});
	let channels = $state<ChannelDraft[]>([]);
	let push = $state<PushState>('unsupported');
	let loadError = $state<string | null>(null);
	let saving = $state(false);
	let testing = $state(false);
	let pushBusy = $state(false);
	let results = $state<ChannelResult[]>([]);
	let fieldError = $state<{ field: string; message: string } | null>(null);
	let nextKey = 0;

	const dirty = $derived(
		!!settings &&
			(JSON.stringify(events) !== JSON.stringify(eventsOf(settings)) ||
				JSON.stringify(channels.map(comparable)) !==
					JSON.stringify(settings.channels.map((c) => comparable(draftOf(c)))))
	);

	function eventsOf(s: NotificationSettings): Record<string, boolean> {
		return Object.fromEntries(notificationKinds.map((k) => [k, s.events[k] ?? true]));
	}

	function draftOf(c: NotificationSettings['channels'][number]): ChannelDraft {
		return {
			key: c.id,
			id: c.id,
			name: c.name,
			kind: c.kind,
			enabled: c.enabled,
			url: '',
			token: '',
			clearToken: false,
			chatId: c.chatId ?? '',
			urlHint: c.urlHint,
			hasUrl: c.hasUrl,
			hasToken: c.hasToken
		};
	}

	function comparable(c: ChannelDraft) {
		return [c.id, c.name, c.kind, c.enabled, c.url, c.token, c.clearToken, c.chatId];
	}

	function apply(loaded: { settings: NotificationSettings; etag: string }) {
		settings = loaded.settings;
		etag = loaded.etag;
		events = eventsOf(loaded.settings);
		channels = loaded.settings.channels.map(draftOf);
	}

	onMount(async () => {
		try {
			apply(await getNotificationSettings());
		} catch (error) {
			loadError = error instanceof Error ? error.message : String(error);
		}
		push = await getBridge()
			.pushState()
			.catch(() => 'unsupported' as const);
	});

	function input(c: ChannelDraft): NotificationChannelInput {
		return {
			id: c.id,
			name: c.name.trim(),
			kind: c.kind,
			enabled: c.enabled,
			url: c.url.trim() || null,
			token: c.token.trim() || null,
			clearToken: c.clearToken && !c.token.trim(),
			chatId: c.kind === 'Telegram' ? c.chatId.trim() || null : null
		};
	}

	async function save(webPush = settings?.webPush ?? false, withChannels = true) {
		saving = true;
		fieldError = null;
		try {
			apply(
				await saveNotificationSettings(etag, {
					events,
					webPush,
					channels: withChannels ? channels.map(input) : null
				})
			);
			toast.success(t('notificationSettings.saved'));
			return true;
		} catch (error) {
			if (error instanceof ApiError && error.status === 412) {
				toast.error(t('notificationSettings.conflict'));
				apply(await getNotificationSettings());
			} else if (error instanceof ApiError && error.errorCode === 'invalid_notification_settings') {
				fieldError = { field: error.field ?? '', message: error.detail ?? error.title };
			} else {
				toast.error(error instanceof ApiError ? (error.detail ?? error.title) : String(error));
			}
			return false;
		} finally {
			saving = false;
		}
	}

	async function enablePush() {
		pushBusy = true;
		try {
			const bridge = getBridge();
			const subscription = await bridge.subscribePush(await vapidPublicKey());
			if (!subscription) {
				push = await bridge.pushState();
				toast.error(
					push === 'denied'
						? t('notificationSettings.push.denied')
						: t('notificationSettings.push.unsupported')
				);
				return;
			}
			localStorage.setItem(subscriptionKey, await registerPushSubscription(subscription));
			push = 'subscribed';
			if (!settings?.webPush) await save(true, false);
		} catch (error) {
			toast.error(error instanceof ApiError ? (error.detail ?? error.title) : String(error));
		} finally {
			pushBusy = false;
		}
	}

	async function disablePush() {
		pushBusy = true;
		try {
			await getBridge().unsubscribePush();
			const id = localStorage.getItem(subscriptionKey);
			localStorage.removeItem(subscriptionKey);
			if (id) await deletePushSubscription(id).catch(() => {});
			push = 'unsubscribed';
		} finally {
			pushBusy = false;
		}
	}

	function addChannel() {
		channels.push({
			key: `new-${nextKey++}`,
			id: null,
			name: '',
			kind: 'Ntfy',
			enabled: true,
			url: '',
			token: '',
			clearToken: false,
			chatId: '',
			urlHint: null,
			hasUrl: false,
			hasToken: false
		});
	}

	async function test() {
		testing = true;
		try {
			results = await testNotifications();
			if (results.length === 0) toast.info(t('notificationSettings.test.none'));
		} catch (error) {
			toast.error(error instanceof ApiError ? (error.detail ?? error.title) : String(error));
		} finally {
			testing = false;
		}
	}

	function errorFor(index: number): string | null {
		const prefix = `channels[${index}]`;
		return fieldError && fieldError.field.startsWith(prefix) ? fieldError.message : null;
	}
</script>

<div class="flex flex-col gap-4" data-testid="notification-settings">
	{#if loadError}
		<p role="alert" class="text-sm text-destructive">{loadError}</p>
	{:else if settings}
		<Card class="flex flex-col gap-3 p-5">
			<div class="flex flex-col gap-1">
				<h2 class="text-base font-semibold">{t('notificationSettings.push.title')}</h2>
				<p class="text-sm text-muted-foreground">{t('notificationSettings.push.body')}</p>
			</div>
			<div class="flex flex-wrap items-center gap-3">
				{#if push === 'subscribed'}
					<span class="text-sm" data-testid="push-state">{t('notificationSettings.push.on')}</span>
					<Button variant="outline" size="sm" disabled={pushBusy} onclick={disablePush}>
						{t('notificationSettings.push.disable')}
					</Button>
				{:else if push === 'unsubscribed'}
					<Button size="sm" disabled={pushBusy} onclick={enablePush}>
						<BellRing />{t('notificationSettings.push.enable')}
					</Button>
				{:else}
					<span class="text-sm text-muted-foreground" data-testid="push-state">
						{push === 'denied'
							? t('notificationSettings.push.denied')
							: t('notificationSettings.push.unsupported')}
					</span>
				{/if}
			</div>
			{#if push !== 'unsupported'}
				<label class="flex items-center gap-2 text-sm">
					<input
						type="checkbox"
						class="accent-primary"
						checked={settings.webPush}
						disabled={saving}
						onchange={(e) => void save(e.currentTarget.checked, false)}
					/>
					{t('notificationSettings.push.account')}
				</label>
			{/if}
		</Card>

		<Card class="flex flex-col gap-3 p-5">
			<div class="flex flex-col gap-1">
				<h2 class="text-base font-semibold">{t('notificationSettings.events.title')}</h2>
				<p class="text-sm text-muted-foreground">{t('notificationSettings.events.body')}</p>
			</div>
			<ul class="flex flex-col gap-2">
				{#each notificationKinds as kind (kind)}
					<li>
						<label class="flex items-center gap-2 text-sm">
							<input type="checkbox" class="accent-primary" bind:checked={events[kind]} />
							{t(`notificationSettings.event.${kind}`)}
						</label>
					</li>
				{/each}
			</ul>
		</Card>

		<Card class="flex flex-col gap-4 p-5">
			<div class="flex flex-col gap-1">
				<h2 class="text-base font-semibold">{t('notificationSettings.channels.title')}</h2>
				<p class="text-sm text-muted-foreground">{t('notificationSettings.channels.body')}</p>
			</div>
			{#each channels as channel, index (channel.key)}
				{@const id = `channel-${channel.key}`}
				{@const error = errorFor(index)}
				<fieldset class="flex flex-col gap-3 rounded-md border p-3" data-testid="channel">
					<legend class="sr-only">{channel.name || t('notificationSettings.channels.new')}</legend>
					<div class="grid gap-3 sm:grid-cols-2">
						<div class="flex flex-col gap-1.5">
							<Label for={`${id}-name`}>{t('notificationSettings.channels.name')}</Label>
							<Input id={`${id}-name`} bind:value={channel.name} maxlength={100} />
						</div>
						<div class="flex flex-col gap-1.5">
							<Label for={`${id}-kind`}>{t('notificationSettings.channels.kind')}</Label>
							<select
								id={`${id}-kind`}
								bind:value={channel.kind}
								disabled={channel.id !== null}
								class="h-9 rounded-md border border-input bg-surface px-3 text-sm shadow-xs"
							>
								{#each kinds as kind (kind)}
									<option value={kind}>{t(`notificationSettings.kind.${kind}`)}</option>
								{/each}
							</select>
						</div>
						{#if channel.kind !== 'Telegram'}
							<div class="flex flex-col gap-1.5 sm:col-span-2">
								<Label for={`${id}-url`}>{t(`notificationSettings.url.${channel.kind}`)}</Label>
								<Input
									id={`${id}-url`}
									type="url"
									bind:value={channel.url}
									autocomplete="off"
									placeholder={channel.hasUrl
										? t('notificationSettings.channels.stored', { hint: channel.urlHint ?? '' })
										: ''}
								/>
							</div>
						{/if}
						<div class="flex flex-col gap-1.5">
							<Label for={`${id}-token`}>{t(`notificationSettings.token.${channel.kind}`)}</Label>
							<Input
								id={`${id}-token`}
								type="password"
								bind:value={channel.token}
								autocomplete="off"
								placeholder={channel.hasToken && !channel.clearToken
									? t('notificationSettings.channels.storedToken')
									: ''}
							/>
							{#if channel.hasToken && channel.kind !== 'Telegram' && channel.kind !== 'Gotify'}
								<label class="flex items-center gap-2 text-xs text-muted-foreground">
									<input type="checkbox" class="accent-primary" bind:checked={channel.clearToken} />
									{t('notificationSettings.channels.clearToken')}
								</label>
							{/if}
						</div>
						{#if channel.kind === 'Telegram'}
							<div class="flex flex-col gap-1.5">
								<Label for={`${id}-chat`}>{t('notificationSettings.channels.chatId')}</Label>
								<Input id={`${id}-chat`} bind:value={channel.chatId} />
							</div>
						{/if}
					</div>
					{#if error}<p role="alert" class="text-xs text-destructive">{error}</p>{/if}
					<div class="flex items-center gap-3">
						<label class="flex items-center gap-2 text-sm">
							<input type="checkbox" class="accent-primary" bind:checked={channel.enabled} />
							{t('notificationSettings.channels.enabled')}
						</label>
						<Button
							variant="ghost"
							size="sm"
							class="ml-auto text-destructive"
							onclick={() => channels.splice(index, 1)}
						>
							<Trash2 />{t('notificationSettings.channels.remove')}
						</Button>
					</div>
				</fieldset>
			{/each}
			<div class="flex flex-wrap gap-2">
				<Button variant="outline" size="sm" onclick={addChannel}>
					<Plus />{t('notificationSettings.channels.add')}
				</Button>
				<Button
					variant="outline"
					size="sm"
					disabled={testing || dirty}
					title={dirty ? t('notificationSettings.test.saveFirst') : undefined}
					onclick={test}
				>
					<Send />{t('notificationSettings.test.button')}
				</Button>
			</div>
			{#if results.length}
				<ul class="flex flex-col gap-1 text-sm" data-testid="test-results">
					{#each results as result, i (i)}
						<li class={result.ok ? 'text-status-running' : 'text-destructive'}>
							{result.channel}: {result.ok
								? t('notificationSettings.test.ok')
								: (result.error ?? t('notificationSettings.test.failed'))}
						</li>
					{/each}
				</ul>
			{/if}
		</Card>

		<div class="flex justify-end">
			<Button disabled={!dirty || saving} onclick={() => void save()}>
				{t('notificationSettings.save')}
			</Button>
		</div>
	{/if}
</div>
