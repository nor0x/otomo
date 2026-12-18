<script lang="ts">
	import { onMount } from 'svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { getBridge } from '#lib/native/index.ts';
	import { NativeBridgeError, type AppLockSetting, type NativeBridge } from '#lib/native/bridge.ts';
	import AppUpdateSettings from './app-update-settings.svelte';
	import DesktopServerSettings from './desktop-server-settings.svelte';

	/**
	 * Settings → This device (native apps only, spec 21 NA-09, NA-11): the app lock, kept on the device (D43), and in the
	 * desktop apps their updates (spec 24) and the settings of this computer's server (D48, D49).
	 */
	let {
		bridge = getBridge()
	}: {
		bridge?: Pick<
			NativeBridge,
			'getAppLock' | 'setAppLock' | 'getDesktopSettings' | 'setDesktopSettings'
		>;
	} = $props();

	let setting = $state<AppLockSetting | null>(null);
	let busy = $state(false);
	let message = $state<MessageKey | null>(null);

	async function load() {
		try {
			setting = await bridge.getAppLock();
		} catch {
			setting = { available: false, enabled: false };
		}
	}

	onMount(() => void load());

	async function change(input: HTMLInputElement) {
		busy = true;
		message = null;
		try {
			await bridge.setAppLock(input.checked);
		} catch (error) {
			const code = error instanceof NativeBridgeError ? error.code : null;
			message =
				code === 'cancelled'
					? 'device.appLock.cancelled'
					: code === 'unsupported'
						? 'device.appLock.unsupported'
						: 'device.appLock.failed';
		}
		await load();
		// The click toggled the box; it shows what the app now has (unchanged after a declined prompt).
		input.checked = setting?.enabled ?? false;
		busy = false;
	}
</script>

<div class="flex flex-col gap-4">
	<Card class="flex flex-col gap-4 p-5" data-testid="device-settings">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.device')}</h2>
			<p class="text-sm text-muted-foreground">{t('device.body')}</p>
		</div>
		{#if setting}
			<div class="flex flex-col gap-1.5">
				<label class="flex items-center gap-2 text-sm font-medium">
					<input
						type="checkbox"
						class="accent-primary"
						data-testid="device-app-lock"
						checked={setting.enabled}
						disabled={busy || !setting.available}
						onchange={(e) => void change(e.currentTarget)}
					/>
					{t('device.appLock')}
				</label>
				<p class="text-xs text-muted-foreground">
					{t(setting.available ? 'device.appLock.help' : 'device.appLock.unavailable')}
				</p>
				{#if message}
					<p class="text-xs text-destructive" role="status">{t(message)}</p>
				{/if}
			</div>
		{/if}
	</Card>
	<AppUpdateSettings />
	<DesktopServerSettings {bridge} />
</div>
