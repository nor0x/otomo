<script lang="ts">
	import { onDestroy } from 'svelte';
	import { ApiError } from '#lib/api/errors.ts';
	import { startPairing, type Pairing } from '#lib/api/devices.ts';
	import QrCode from '#lib/components/qr-code.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { isLoopbackUrl, parsePairingLink } from '#lib/native/pairing.ts';
	import ConfirmPasswordForm from './confirm-password-form.svelte';

	/**
	 * "Pair a device" (spec 03 §5.6, spec 21 NA-11): a single-use code for 5 minutes, its `otomo://pair` link as a QR
	 * code and as text, and the server address inside it (the desktop's `PublicBaseUrl`, D48). Opening the dialog asks
	 * the server for a code; "New code" asks again once it expired. A code needs a fresh authentication (D56): when the
	 * server asks for one, the dialog asks for the password and then for the code again. A link with a loopback address
	 * works only on the server's computer, so the dialog says how to set the address other devices use (D56).
	 */
	let {
		open = $bindable(false),
		pair = startPairing,
		confirm,
		now = () => Date.now()
	}: {
		open?: boolean;
		pair?: () => Promise<Pairing>;
		confirm?: (password: string) => Promise<unknown>;
		now?: () => number;
	} = $props();

	let pairing = $state<Pairing | null>(null);
	let error = $state('');
	let needsPassword = $state(false);
	let remaining = $state(0);
	let copied = $state(false);
	let timer: ReturnType<typeof setInterval> | undefined;

	const target = $derived(pairing ? parsePairingLink(pairing.qrPayload) : null);
	const insecure = $derived(target?.url.startsWith('http://') ?? false);
	const loopback = $derived(target ? isLoopbackUrl(target.url) : false);

	function tick() {
		remaining = pairing
			? Math.max(0, Math.ceil((Date.parse(pairing.expiresAt) - now()) / 1000))
			: 0;
	}

	async function next() {
		error = '';
		copied = false;
		pairing = null;
		try {
			pairing = await pair();
		} catch (e) {
			if (e instanceof ApiError && e.errorCode === 'reauthentication_required') {
				needsPassword = true;
				return;
			}
			error = t('device.pair.failed', {
				reason: e instanceof ApiError ? (e.detail ?? e.title) : String(e)
			});
		}
		tick();
	}

	$effect(() => {
		if (open) {
			void next();
			timer = setInterval(tick, 1000);
			return () => clearInterval(timer);
		}
		pairing = null;
		needsPassword = false;
	});

	onDestroy(() => clearInterval(timer));

	async function copy() {
		if (!pairing) return;
		await navigator.clipboard.writeText(pairing.qrPayload);
		copied = true;
	}

	const time = $derived(`${Math.floor(remaining / 60)}:${String(remaining % 60).padStart(2, '0')}`);
</script>

<Dialog bind:open title={t('device.pair.title')} description={t('device.pair.body')} class="p-5">
	<div class="flex flex-col gap-4" data-testid="pair-device-dialog">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('device.pair.title')}</h2>
			<p class="text-sm text-muted-foreground">{t('device.pair.body')}</p>
		</div>
		{#if needsPassword}
			<ConfirmPasswordForm
				id="pair-reauth-password"
				reason={t('device.pair.reauthReason')}
				{confirm}
				oncancel={() => (open = false)}
				onconfirmed={() => {
					needsPassword = false;
					return next();
				}}
			/>
		{:else if error}
			<p role="alert" class="text-sm text-destructive">{error}</p>
		{:else if pairing && target}
			{#if remaining > 0}
				<div class="flex flex-col items-center gap-3">
					<QrCode text={pairing.qrPayload} label={t('device.pair.qr')} />
					<dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-sm">
						<dt class="text-muted-foreground">{t('device.pair.server')}</dt>
						<dd class="font-mono break-all" data-testid="pair-server">{target.url}</dd>
						<dt class="text-muted-foreground">{t('device.pair.code')}</dt>
						<dd class="font-mono text-lg tracking-widest" data-testid="pair-code">
							{pairing.code}
						</dd>
					</dl>
					<p class="text-xs text-muted-foreground" data-testid="pair-expires">
						{t('device.pair.expiresIn', { time })}
					</p>
					{#if loopback}
						<p
							class="rounded-md border border-destructive/40 bg-destructive/10 p-2 text-xs text-destructive"
							data-testid="pair-loopback"
						>
							{t('device.pair.loopbackWarning', { url: target.url })}
						</p>
					{:else if insecure}
						<p class="text-xs text-muted-foreground">{t('device.pair.httpWarning')}</p>
					{/if}
				</div>
				<div class="flex flex-col gap-1.5">
					<span class="text-xs text-muted-foreground">{t('device.pair.link')}</span>
					<code class="rounded bg-muted p-2 text-xs break-all" data-testid="pair-link">
						{pairing.qrPayload}
					</code>
				</div>
			{:else}
				<p class="text-sm" role="status">{t('device.pair.expired')}</p>
			{/if}
		{/if}
		<div class={needsPassword ? 'hidden' : 'flex justify-end gap-2'}>
			{#if pairing && remaining > 0}
				<Button variant="outline" onclick={() => void copy()}>
					{copied ? t('device.pair.copied') : t('device.pair.copy')}
				</Button>
			{:else if pairing || error}
				<Button variant="outline" onclick={() => void next()}>{t('device.pair.newCode')}</Button>
			{/if}
			<Button onclick={() => (open = false)}>{t('common.close')}</Button>
		</div>
	</div>
</Dialog>
