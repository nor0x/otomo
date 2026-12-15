<script lang="ts">
	import { onMount } from 'svelte';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import { NativeBridgeError, type NativeBridge, type ServerProfile } from '#lib/native/bridge.ts';
	import { parsePairingLink, serverUrl, suggestProfileName } from '#lib/native/pairing.ts';
	import { t } from '#lib/i18n/t.ts';

	/**
	 * The native app's server profiles and pairing (spec 21 §6.3, §9.1 NA-07), shown on `/connect`. `unauthorized`:
	 * the active server refused the device token, so the form offers to pair it again. `pairLink`: a pairing link the
	 * app was opened with (`/connect?pair=…`, D42); it fills in the form and the user still pairs. Everything the
	 * native side answers is shown as text, never as markup.
	 */
	let {
		bridge,
		unauthorized = false,
		pairLink = null,
		onpairlinkused
	}: {
		bridge: NativeBridge;
		unauthorized?: boolean;
		pairLink?: string | null;
		onpairlinkused?: () => void;
	} = $props();

	const canScan = $derived(bridge.platform === 'android' || bridge.platform === 'ios');

	let profiles = $state<ServerProfile[]>([]);
	let activeId = $state<string | null>(null);
	let loaded = $state(false);
	let listError = $state('');

	let url = $state('');
	let code = $state('');
	let name = $state('');
	let nameEdited = $state(false);
	let busy = $state(false);
	let formError = $state('');

	// Set once a pairing link filled in the form, so the unauthorized prefill does not overwrite it.
	let linked = false;

	let confirmHttpOpen = $state(false);
	let removing = $state<ServerProfile | null>(null);
	let removeOpen = $state(false);
	let removeError = $state('');

	const active = $derived(profiles.find((p) => p.id === activeId) ?? null);

	function message(e: unknown): string {
		if (e instanceof NativeBridgeError) {
			switch (e.code) {
				case 'pairing_failed':
					return t('connect.error.pairing', { detail: e.message });
				case 'unsupported':
					return t('connect.error.unsupported');
				case 'not_found':
					return t('connect.error.notFound');
				default:
					return e.message;
			}
		}
		return e instanceof Error ? e.message : String(e);
	}

	async function load() {
		try {
			const [list, connection] = await Promise.all([bridge.listProfiles(), bridge.getConnection()]);
			profiles = list;
			activeId = connection.profileId;
			if (unauthorized) prefill();
		} catch (e) {
			listError = message(e);
		} finally {
			loaded = true;
		}
	}

	/** Pair again with the server that refused the token: same URL and name, a new code. */
	function prefill() {
		if (linked) return;
		const profile = profiles.find((p) => p.id === activeId);
		if (!profile || profile.isLocal) return;
		url = profile.baseUrl;
		name = profile.name;
		nameEdited = true;
	}

	function onUrlInput() {
		const link = parsePairingLink(url);
		if (link) {
			url = link.url;
			code = link.code;
		}
		if (!nameEdited) {
			const parsed = serverUrl(url);
			name = parsed ? suggestProfileName(parsed) : '';
		}
	}

	/** Fills in the form from an opened pairing link; the user checks it and pairs. */
	function usePairLink(text: string) {
		const link = parsePairingLink(text);
		if (!link) {
			formError = t('connect.error.notAPairingLink');
			return;
		}
		linked = true;
		formError = '';
		url = link.url;
		code = link.code;
		name = suggestProfileName(link.url);
		nameEdited = false;
	}

	$effect(() => {
		if (!pairLink) return;
		usePairLink(pairLink);
		onpairlinkused?.();
	});

	async function scan() {
		formError = '';
		try {
			const text = await bridge.scanQrCode();
			if (text === null) return;
			const link = parsePairingLink(text);
			if (!link) {
				formError = t('connect.error.notALink');
				return;
			}
			url = link.url;
			code = link.code;
			if (!nameEdited) name = suggestProfileName(link.url);
		} catch (e) {
			formError = message(e);
		}
	}

	async function pair(allowPrivateHttp: boolean) {
		const target = serverUrl(url);
		if (!target) {
			formError = t('connect.error.url');
			return;
		}
		busy = true;
		formError = '';
		try {
			// On success the app switches to the new profile and reloads.
			await bridge.addProfileByPairing(
				target,
				code.trim(),
				name.trim() || suggestProfileName(target),
				{
					allowPrivateHttp
				}
			);
		} catch (e) {
			if (e instanceof NativeBridgeError && e.code === 'confirmation_required') {
				confirmHttpOpen = true;
			} else {
				formError = message(e);
			}
		} finally {
			busy = false;
		}
	}

	function submit(event: SubmitEvent) {
		event.preventDefault();
		void pair(false);
	}

	function confirmHttp() {
		confirmHttpOpen = false;
		void pair(true);
	}

	async function open(profile: ServerProfile) {
		listError = '';
		busy = true;
		try {
			// Reloads the app with the chosen server.
			await bridge.switchProfile(profile.id);
		} catch (e) {
			listError = message(e);
		} finally {
			busy = false;
		}
	}

	function askRemove(profile: ServerProfile) {
		removing = profile;
		removeError = '';
		removeOpen = true;
	}

	async function remove() {
		if (!removing) return;
		busy = true;
		removeError = '';
		try {
			await bridge.removeProfile(removing.id);
			removeOpen = false;
			removing = null;
			await load();
		} catch (e) {
			removeError = message(e);
		} finally {
			busy = false;
		}
	}

	onMount(() => void load());
</script>

<div class="flex flex-col gap-4">
	{#if unauthorized && active && !active.isLocal}
		<Card class="border-destructive/40 p-4" role="alert" data-testid="connect-unauthorized">
			<p class="text-sm font-medium">{t('connect.unauthorized.title', { name: active.name })}</p>
			<p class="mt-1 text-sm text-muted-foreground">{t('connect.unauthorized.body')}</p>
			<div class="mt-3 flex justify-end">
				<Button variant="outline" size="sm" onclick={() => askRemove(active)} disabled={busy}>
					{t('connect.remove')}
				</Button>
			</div>
		</Card>
	{/if}

	{#if profiles.length}
		<Card class="p-4">
			<h2 class="mb-3 text-sm font-semibold">{t('connect.profiles')}</h2>
			<ul class="flex flex-col gap-2" data-testid="connect-profiles">
				{#each profiles as profile (profile.id)}
					<li class="flex items-center gap-2">
						<div class="min-w-0 flex-1">
							<p class="flex items-center gap-2 truncate text-sm font-medium">
								{profile.isLocal ? t('connect.local') : profile.name}
								{#if profile.id === activeId}<Badge>{t('connect.active')}</Badge>{/if}
							</p>
							{#if profile.baseUrl}
								<p class="truncate text-xs text-muted-foreground">{profile.baseUrl}</p>
							{/if}
						</div>
						<Button size="sm" variant="outline" onclick={() => open(profile)} disabled={busy}>
							{t('connect.open')}
						</Button>
						{#if !profile.isLocal}
							<Button
								size="sm"
								variant="ghost"
								onclick={() => askRemove(profile)}
								disabled={busy}
								aria-label={t('connect.removeNamed', { name: profile.name })}
							>
								{t('connect.remove')}
							</Button>
						{/if}
					</li>
				{/each}
			</ul>
			{#if listError}<p class="mt-3 text-sm text-destructive" role="alert">{listError}</p>{/if}
		</Card>
	{:else if loaded && listError}
		<p class="text-sm text-destructive" role="alert">{listError}</p>
	{/if}

	<Card class="p-6">
		<h1 class="mb-1 text-xl font-semibold">
			{unauthorized && active && !active.isLocal ? t('connect.pairAgain') : t('connect.add')}
		</h1>
		<p class="mb-5 text-sm text-muted-foreground">{t('connect.addHint')}</p>
		<form class="flex flex-col gap-4" onsubmit={submit} data-testid="connect-pair">
			<FormField
				id="connect-url"
				label={t('connect.url')}
				hint={t('connect.urlHint')}
				bind:value={url}
				oninput={onUrlInput}
				autocomplete="url"
				autocapitalize="off"
				spellcheck="false"
				required
			/>
			<FormField
				id="connect-code"
				label={t('connect.code')}
				bind:value={code}
				autocomplete="one-time-code"
				autocapitalize="characters"
				spellcheck="false"
				maxlength={32}
				required
			/>
			<FormField
				id="connect-name"
				label={t('connect.name')}
				bind:value={name}
				oninput={() => (nameEdited = true)}
				maxlength={100}
			/>
			{#if formError}<p class="text-sm text-destructive" role="alert">{formError}</p>{/if}
			<div class="flex flex-wrap justify-end gap-2">
				{#if canScan}
					<Button variant="outline" onclick={scan} disabled={busy}>{t('connect.scan')}</Button>
				{/if}
				<Button type="submit" disabled={busy}>{t('connect.pair')}</Button>
			</div>
		</form>
	</Card>
</div>

<Dialog bind:open={confirmHttpOpen} title={t('connect.http.title')}>
	<div class="flex flex-col gap-4 p-5" data-testid="connect-http-warning">
		<h2 class="text-base font-semibold">{t('connect.http.title')}</h2>
		<p class="text-sm text-muted-foreground">{t('connect.http.body')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (confirmHttpOpen = false)}>
				{t('common.cancel')}
			</Button>
			<Button variant="destructive" onclick={confirmHttp}>{t('connect.http.confirm')}</Button>
		</div>
	</div>
</Dialog>

<Dialog bind:open={removeOpen} title={t('connect.removeTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('connect.removeTitle')}</h2>
		<p class="text-sm text-muted-foreground">
			{t('connect.removeBody', { name: removing?.name ?? '' })}
		</p>
		{#if removeError}<p class="text-sm text-destructive" role="alert">{removeError}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (removeOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" onclick={remove} disabled={busy}>
				{t('connect.remove')}
			</Button>
		</div>
	</div>
</Dialog>
