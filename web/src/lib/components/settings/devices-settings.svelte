<script lang="ts">
	import { onMount } from 'svelte';
	import { createInfiniteQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import {
		deviceQueryKeys,
		listDevices,
		revokeDevice,
		startPairing,
		type Device,
		type DevicePage,
		type Pairing
	} from '#lib/api/devices.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { ago, formatDate } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import type { NativeBridge } from '#lib/native/bridge.ts';
	import { getBridge } from '#lib/native/index.ts';
	import { localProfileId } from '#lib/session-guard.ts';
	import PairDeviceDialog from './pair-device-dialog.svelte';

	/**
	 * Settings → Devices & pairing (spec 03 §7, API-13, D56): the devices paired with this server, newest first, with
	 * "Revoke" behind a confirmation (also for the device this app uses, which then signs out); revoked devices in a
	 * collapsed list; and "Pair a device". In a desktop app whose own server does not let other devices connect, the
	 * page points to Settings → This device instead of making a code no other device could use.
	 */
	let {
		bridge = getBridge(),
		list = listDevices,
		revoke = revokeDevice,
		pair = startPairing,
		confirm
	}: {
		bridge?: Pick<NativeBridge, 'getDesktopSettings' | 'getConnection'>;
		list?: (revoked: boolean, cursor?: string) => Promise<DevicePage>;
		revoke?: (id: string) => Promise<void>;
		pair?: () => Promise<Pairing>;
		confirm?: (password: string) => Promise<unknown>;
	} = $props();

	const queryClient = useQueryClient();
	let showRevoked = $state(false);

	function devices(revoked: () => boolean, enabled: () => boolean) {
		return createInfiniteQuery(() => ({
			queryKey: deviceQueryKeys.list(revoked()),
			queryFn: ({ pageParam }: { pageParam: string | undefined }) => list(revoked(), pageParam),
			initialPageParam: undefined as string | undefined,
			getNextPageParam: (page: DevicePage) => page.nextCursor ?? undefined,
			enabled: enabled()
		}));
	}
	const active = devices(
		() => false,
		() => true
	);
	const revokedList = devices(
		() => true,
		() => showRevoked
	);
	const activeItems = $derived(active.data?.pages.flatMap((p) => p.items) ?? []);
	const revokedItems = $derived(revokedList.data?.pages.flatMap((p) => p.items) ?? []);

	/** Whether this is a desktop app on its own server that other devices cannot reach now (D56). */
	let desktopNotSharing = $state(false);
	onMount(async () => {
		try {
			const [settings, connection] = await Promise.all([
				bridge.getDesktopSettings(),
				bridge.getConnection()
			]);
			desktopNotSharing =
				settings.available && connection.profileId === localProfileId && settings.sharing !== 'on';
		} catch {
			desktopNotSharing = false;
		}
	});

	let pairOpen = $state(false);
	let revoking = $state<Device | null>(null);
	let busy = $state(false);
	let revokeError = $state('');

	const platforms: Record<Device['platform'], MessageKey> = {
		Web: 'devices.platform.Web',
		Windows: 'devices.platform.Windows',
		MacOS: 'devices.platform.MacOS',
		Linux: 'devices.platform.Linux',
		IOS: 'devices.platform.IOS',
		Android: 'devices.platform.Android'
	};

	function startRevoke(device: Device) {
		revokeError = '';
		revoking = device;
	}

	async function confirmRevoke() {
		const device = revoking;
		if (!device) return;
		busy = true;
		revokeError = '';
		try {
			await revoke(device.id);
			revoking = null;
			toast.success(t('devices.revoked', { name: device.name }));
			// Revoking this app's own device makes the next request answer 401, which signs this app out.
			await queryClient.invalidateQueries({ queryKey: deviceQueryKeys.all });
		} catch (e) {
			revokeError = t('devices.revokeFailed', {
				reason: e instanceof ApiError ? (e.detail ?? e.title) : String(e)
			});
		} finally {
			busy = false;
		}
	}

	// A pairing makes a new device: show it once the dialog closes.
	let pairedSinceOpen = false;
	$effect(() => {
		if (pairOpen) pairedSinceOpen = true;
		else if (pairedSinceOpen) {
			pairedSinceOpen = false;
			void queryClient.invalidateQueries({ queryKey: deviceQueryKeys.list(false) });
		}
	});
</script>

{#snippet deviceRow(device: Device)}
	<li class="flex flex-wrap items-center gap-x-3 gap-y-1 py-3" data-testid="device-row">
		<div class="flex min-w-0 flex-1 flex-col gap-0.5">
			<div class="flex items-center gap-2">
				<span class="truncate font-medium" data-testid="device-name">{device.name}</span>
				{#if device.isCurrent}
					<Badge class="bg-muted text-foreground">{t('devices.current')}</Badge>
				{/if}
			</div>
			<span class="text-xs text-muted-foreground">
				{t(platforms[device.platform])} · {t('devices.paired', {
					date: formatDate(device.createdAt)
				})}
				{#if device.revokedAt}
					· {t('devices.revokedAt', { date: formatDate(device.revokedAt) })}
				{:else}
					· {device.lastSeenAt
						? t('devices.lastSeen', { when: ago(device.lastSeenAt) })
						: t('devices.neverSeen')}
				{/if}
			</span>
		</div>
		{#if !device.revokedAt}
			<Button
				variant="outline"
				size="sm"
				onclick={() => startRevoke(device)}
				aria-label={t('devices.revokeNamed', { name: device.name })}
				data-testid="device-revoke"
			>
				{t('devices.revoke')}
			</Button>
		{/if}
	</li>
{/snippet}

<Card class="flex flex-col gap-4 p-5" data-testid="devices-settings">
	<div class="flex flex-wrap items-start justify-between gap-3">
		<div class="flex max-w-prose flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.devices')}</h2>
			<p class="text-sm text-muted-foreground">{t('devices.body')}</p>
		</div>
		{#if !desktopNotSharing}
			<Button onclick={() => (pairOpen = true)} data-testid="devices-pair">
				{t('device.pair.title')}
			</Button>
		{/if}
	</div>

	{#if desktopNotSharing}
		<p class="rounded-md border bg-muted p-3 text-sm" data-testid="devices-not-sharing">
			{t('devices.notSharing')}
			<a href="/settings/device" class="font-medium text-primary underline underline-offset-4">
				{t('devices.notSharingLink')}
			</a>
		</p>
	{/if}

	{#if active.isPending}
		<p class="text-sm text-muted-foreground" role="status">{t('common.loading')}</p>
	{:else if active.isError}
		<p class="text-sm text-destructive" role="alert">{t('devices.loadFailed')}</p>
	{:else if activeItems.length === 0}
		<p class="text-sm text-muted-foreground" data-testid="devices-empty">{t('devices.empty')}</p>
	{:else}
		<ul class="divide-y" aria-label={t('devices.activeList')} data-testid="devices-active">
			{#each activeItems as device (device.id)}
				{@render deviceRow(device)}
			{/each}
		</ul>
		{#if active.hasNextPage}
			<Button
				variant="outline"
				size="sm"
				class="self-start"
				disabled={active.isFetchingNextPage}
				onclick={() => void active.fetchNextPage()}
			>
				{t('devices.more')}
			</Button>
		{/if}
	{/if}

	<div class="flex flex-col gap-2 border-t pt-3">
		<Button
			variant="ghost"
			size="sm"
			class="self-start"
			aria-expanded={showRevoked}
			aria-controls="revoked-devices"
			onclick={() => (showRevoked = !showRevoked)}
			data-testid="devices-show-revoked"
		>
			{showRevoked ? t('devices.hideRevoked') : t('devices.showRevoked')}
		</Button>
		<div id="revoked-devices" hidden={!showRevoked}>
			{#if showRevoked}
				{#if revokedList.isPending}
					<p class="text-sm text-muted-foreground" role="status">{t('common.loading')}</p>
				{:else if revokedItems.length === 0}
					<p class="text-sm text-muted-foreground">{t('devices.noneRevoked')}</p>
				{:else}
					<ul class="divide-y" aria-label={t('devices.revokedList')} data-testid="devices-revoked">
						{#each revokedItems as device (device.id)}
							{@render deviceRow(device)}
						{/each}
					</ul>
					{#if revokedList.hasNextPage}
						<Button
							variant="outline"
							size="sm"
							disabled={revokedList.isFetchingNextPage}
							onclick={() => void revokedList.fetchNextPage()}
						>
							{t('devices.more')}
						</Button>
					{/if}
				{/if}
			{/if}
		</div>
	</div>
</Card>

<PairDeviceDialog bind:open={pairOpen} {pair} {confirm} />

<Dialog
	bind:open={() => revoking !== null, (v) => !v && (revoking = null)}
	title={t('devices.revokeTitle', { name: revoking?.name ?? '' })}
	class="p-5"
>
	<div class="flex flex-col gap-3" data-testid="device-revoke-dialog">
		<h2 class="text-base font-semibold">
			{t('devices.revokeTitle', { name: revoking?.name ?? '' })}
		</h2>
		<p class="text-sm text-muted-foreground">{t('devices.revokeBody')}</p>
		{#if revoking?.isCurrent}
			<p
				class="rounded-md border border-destructive/40 bg-destructive/10 p-2 text-sm text-destructive"
				data-testid="device-revoke-current"
			>
				{t('devices.revokeCurrent')}
			</p>
		{/if}
		{#if revokeError}<p class="text-sm text-destructive" role="alert">{revokeError}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (revoking = null)}>{t('common.cancel')}</Button>
			<Button
				variant="destructive"
				disabled={busy}
				onclick={() => void confirmRevoke()}
				data-testid="device-revoke-confirm"
			>
				{t('devices.revoke')}
			</Button>
		</div>
	</div>
</Dialog>
