<script lang="ts">
	import { onMount } from 'svelte';
	import { getConnection } from '#lib/api/client.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		getMe,
		setFirstPassword,
		startPairing,
		type Me,
		type Pairing
	} from '#lib/api/devices.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import {
		NativeBridgeError,
		type DesktopSettingsState,
		type NativeBridge
	} from '#lib/native/bridge.ts';
	import { forgetRoute, rememberRoute } from '#lib/native/return-route.ts';
	import PairDeviceDialog from './pair-device-dialog.svelte';

	/**
	 * Settings → This device, desktop apps only (spec 21 NA-11, D48, D49): keep the embedded server running, let other
	 * devices connect on a fixed port and an address they can reach, set the owner's first password that requires, and
	 * pair a device. The native side decides and checks everything again; this form only collects the choice.
	 */
	let {
		bridge,
		me = getMe,
		setPassword = setFirstPassword,
		pair = startPairing,
		connectionUrl = () => getConnection().baseUrl
	}: {
		bridge: Pick<NativeBridge, 'getDesktopSettings' | 'setDesktopSettings'>;
		me?: () => Promise<Me>;
		setPassword?: (password: string) => Promise<void>;
		pair?: () => Promise<Pairing>;
		/** The server URL the SPA uses now (the API client's). */
		connectionUrl?: () => string;
	} = $props();

	let current = $state<DesktopSettingsState | null>(null);
	let hasPassword = $state<boolean | null>(null);
	let keep = $state(false);
	let allow = $state(false);
	let port = $state('5280');
	let choice = $state('other');
	let other = $state('');
	let busy = $state(false);
	let message = $state<{ key: MessageKey; error: boolean } | null>(null);
	let pairOpen = $state(false);

	let password = $state('');
	let repeat = $state('');
	let passwordError = $state('');
	let passwordDone = $state(false);

	const portNumber = $derived(/^\d{1,5}$/.test(port.trim()) ? Number(port.trim()) : NaN);
	const portValid = $derived(
		Number.isInteger(portNumber) && portNumber >= 1024 && portNumber <= 65535
	);
	const chosenUrl = $derived(
		choice === 'other'
			? other.trim().replace(/\/+$/, '')
			: `http://${choice}:${portValid ? portNumber : port.trim()}`
	);
	const otherValid = $derived(
		choice !== 'other' || /^https:\/\/[^\s/?#@]+(\/[^\s?#]*)?$/.test(chosenUrl)
	);
	const savedGone = $derived.by(() => {
		const saved = current;
		return (
			saved?.publicBaseUrl?.startsWith('http://') === true &&
			!saved.addresses.some((a) => saved.publicBaseUrl === `http://${a.address}:${saved.port}`)
		);
	});
	const dirty = $derived(
		current !== null &&
			(keep !== current.keepServerRunning ||
				allow !== current.allowOtherDevices ||
				(allow && (port.trim() !== String(current.port) || chosenUrl !== current.publicBaseUrl)))
	);
	const needsPassword = $derived(allow && hasPassword === false && current?.sharing !== 'stopped');
	const canSave = $derived(
		dirty &&
			!busy &&
			(!allow || (portValid && otherValid && chosenUrl.length > 0 && !needsPassword))
	);

	function fill(next: DesktopSettingsState) {
		current = next;
		keep = next.keepServerRunning;
		allow = next.allowOtherDevices;
		port = String(next.port);
		const match = next.addresses.find(
			(a) => next.publicBaseUrl === `http://${a.address}:${next.port}`
		);
		if (match) {
			choice = match.address;
		} else if (next.publicBaseUrl?.startsWith('https://')) {
			choice = 'other';
			other = next.publicBaseUrl;
		} else {
			choice = next.addresses[0]?.address ?? 'other';
		}
	}

	async function load() {
		try {
			fill(await bridge.getDesktopSettings());
		} catch {
			current = null;
			return;
		}
		if (current?.available && current.sharing !== 'stopped') {
			try {
				hasPassword = (await me()).hasPassword;
			} catch {
				hasPassword = null;
			}
		}
	}

	onMount(() => void load());

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (!current || !canSave) return;
		busy = true;
		message = null;
		// A new server URL (the server moved to the fixed port) makes the app load the SPA again: come back here
		// (spec 21 NA-11). The answer can reach this page just before that reload, so the route is forgotten only when
		// the URL stays.
		rememberRoute(location.pathname);
		let reloading = false;
		try {
			const next = await bridge.setDesktopSettings({
				keepServerRunning: keep,
				allowOtherDevices: allow,
				port: allow && portValid ? portNumber : current.port,
				publicBaseUrl: allow ? chosenUrl : current.publicBaseUrl
			});
			reloading = next.sharing === 'on' && connectionUrl() !== `http://127.0.0.1:${next.port}`;
			fill(next);
			message = { key: 'device.server.saved', error: false };
		} catch (error) {
			const code = error instanceof NativeBridgeError ? error.code : null;
			message = {
				key:
					code === 'password_required' || code === 'not_connected' || code === 'invalid_argument'
						? `device.server.error.${code}`
						: 'device.server.error.failed',
				error: true
			};
			if (code === 'password_required') hasPassword = false;
		} finally {
			if (!reloading) forgetRoute();
			busy = false;
		}
	}

	async function submitPassword(event: SubmitEvent) {
		event.preventDefault();
		passwordError = '';
		if (password.length < 8) {
			passwordError = t('device.server.password.tooShort');
			return;
		}
		if (password !== repeat) {
			passwordError = t('device.server.password.mismatch');
			return;
		}
		try {
			await setPassword(password);
			password = '';
			repeat = '';
			hasPassword = true;
			passwordDone = true;
		} catch (e) {
			passwordError =
				e instanceof ApiError
					? (Object.values(e.errors).flat()[0] ?? e.detail ?? e.title)
					: t('device.server.password.failed');
		}
	}
</script>

{#if current?.available}
	<Card class="flex flex-col gap-4 p-5" data-testid="desktop-server-settings">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('device.server')}</h2>
			<p class="text-sm text-muted-foreground">{t('device.server.body')}</p>
		</div>

		<form class="flex flex-col gap-4" onsubmit={save}>
			<div class="flex flex-col gap-1.5">
				<label class="flex items-center gap-2 text-sm font-medium">
					<input
						type="checkbox"
						class="accent-primary"
						data-testid="desktop-keep-running"
						bind:checked={keep}
						disabled={busy}
					/>
					{t('device.server.keepRunning')}
				</label>
				<p class="text-xs text-muted-foreground">{t('device.server.keepRunning.help')}</p>
			</div>

			<div class="flex flex-col gap-1.5">
				<label class="flex items-center gap-2 text-sm font-medium">
					<input
						type="checkbox"
						class="accent-primary"
						data-testid="desktop-allow-other-devices"
						bind:checked={allow}
						disabled={busy}
					/>
					{t('device.server.allowOtherDevices')}
				</label>
				<p class="text-xs text-muted-foreground">{t('device.server.allowOtherDevices.help')}</p>
				{#if allow && !keep}
					<p class="text-xs text-muted-foreground">
						{t('device.server.allowOtherDevices.keepRunningNote')}
					</p>
				{/if}
			</div>

			{#if allow}
				<div class="flex flex-col gap-1.5">
					<Label for="desktop-port">{t('device.server.port')}</Label>
					<Input
						id="desktop-port"
						class="w-32"
						inputmode="numeric"
						bind:value={port}
						aria-invalid={!portValid}
						disabled={busy}
						data-testid="desktop-port"
					/>
					<p class="text-xs {portValid ? 'text-muted-foreground' : 'text-destructive'}">
						{t(portValid ? 'device.server.port.help' : 'device.server.port.invalid')}
					</p>
				</div>

				<fieldset class="flex flex-col gap-1.5" disabled={busy}>
					<legend class="mb-1 text-sm font-medium">{t('device.server.address')}</legend>
					{#if current.addresses.length === 0}
						<p class="text-xs text-muted-foreground">{t('device.server.address.none')}</p>
					{/if}
					{#each current.addresses as address (address.address)}
						<label class="flex items-center gap-2 text-sm">
							<input
								type="radio"
								name="desktop-address"
								value={address.address}
								bind:group={choice}
								data-testid="desktop-address"
							/>
							{t(
								address.kind === 'tailscale'
									? 'device.server.address.tailscale'
									: 'device.server.address.lan',
								{
									address: address.address,
									name: address.interfaceName || '?'
								}
							)}
						</label>
					{/each}
					<label class="flex items-center gap-2 text-sm">
						<input type="radio" name="desktop-address" value="other" bind:group={choice} />
						{t('device.server.address.other')}
					</label>
					{#if choice === 'other'}
						<Input
							bind:value={other}
							placeholder={t('device.server.address.otherPlaceholder')}
							aria-invalid={!otherValid}
							aria-label={t('device.server.address.other')}
							data-testid="desktop-address-other"
						/>
						{#if !otherValid && other.trim()}
							<p class="text-xs text-destructive">{t('device.server.address.invalid')}</p>
						{/if}
					{/if}
					{#if savedGone && current.publicBaseUrl}
						<p class="text-xs text-destructive" data-testid="desktop-address-gone">
							{t('device.server.address.gone', { address: current.publicBaseUrl })}
						</p>
					{/if}
				</fieldset>
			{/if}

			<div class="flex flex-wrap items-center gap-3">
				<Button type="submit" disabled={!canSave} data-testid="desktop-save">
					{busy ? t('device.server.saving') : t('device.server.save')}
				</Button>
				{#if dirty && !busy}
					<p class="text-xs text-muted-foreground">{t('device.server.restartNote')}</p>
				{/if}
				{#if message}
					<p
						class="text-xs {message.error ? 'text-destructive' : 'text-muted-foreground'}"
						role="status"
						data-testid="desktop-message"
					>
						{t(message.key)}
					</p>
				{/if}
			</div>
		</form>

		{#if needsPassword}
			<form
				class="flex flex-col gap-2 rounded-md border p-3"
				onsubmit={submitPassword}
				data-testid="desktop-password"
			>
				<p class="text-sm">{t('device.server.password.needed')}</p>
				<Label for="desktop-password-new">{t('device.server.password.new')}</Label>
				<Input
					id="desktop-password-new"
					type="password"
					autocomplete="new-password"
					bind:value={password}
				/>
				<Label for="desktop-password-repeat">{t('device.server.password.repeat')}</Label>
				<Input
					id="desktop-password-repeat"
					type="password"
					autocomplete="new-password"
					bind:value={repeat}
				/>
				{#if passwordError}<p role="alert" class="text-xs text-destructive">{passwordError}</p>{/if}
				<div>
					<Button type="submit" variant="outline" disabled={!password || !repeat}>
						{t('device.server.password.set')}
					</Button>
				</div>
			</form>
		{:else if passwordDone}
			<p class="text-xs text-muted-foreground" role="status">{t('device.server.password.done')}</p>
		{/if}

		<div class="flex flex-col gap-2 border-t pt-4" data-testid="desktop-sharing-status">
			{#if current.sharing === 'on' && current.publicBaseUrl}
				<p class="text-sm">{t('device.server.status.on', { url: current.publicBaseUrl })}</p>
			{:else if current.sharing === 'portInUse'}
				<p class="text-sm text-destructive">
					{t('device.server.status.portInUse', { port: current.port })}
				</p>
			{:else if current.sharing === 'stopped'}
				<p class="text-sm text-muted-foreground">{t('device.server.status.stopped')}</p>
			{/if}
			{#if current.sharing === 'on'}
				<div>
					<Button variant="outline" onclick={() => (pairOpen = true)} data-testid="desktop-pair">
						{t('device.server.pair')}
					</Button>
				</div>
			{/if}
		</div>
	</Card>
	<PairDeviceDialog bind:open={pairOpen} {pair} />
{/if}
