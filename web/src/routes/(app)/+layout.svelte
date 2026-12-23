<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { api, getConnection } from '#lib/api/client.ts';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import AppShell from '#lib/components/shell/app-shell.svelte';
	import AppUpdateBanner from '#lib/components/shell/app-update-banner.svelte';
	import NewBuildBanner from '#lib/components/shell/new-build-banner.svelte';
	import ServerUpdateNotice from '#lib/components/shell/server-update-notice.svelte';
	import { getBridge } from '#lib/native/index.ts';
	import { notifyWhenUnfocused, type NotificationEventData } from '#lib/native/native-events.ts';
	import { createSignalRConnection, useHub } from '#lib/realtime/hub.svelte.ts';
	import { followResume } from '#lib/realtime/resume.ts';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { mode } from 'mode-watcher';
	import { appTheme } from '#lib/home/app-theme.svelte.ts';
	import { homePreference } from '#lib/home/preference.svelte.ts';
	import { speechStatus } from '#lib/speech/speech-status.svelte.ts';
	import { clearMessageDrafts } from '#lib/state/message-drafts.svelte.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import type { LayoutProps } from './$types';

	let { children }: LayoutProps = $props();

	const hub = useHub(() => {
		const connection = getConnection();
		return createSignalRConnection(connection.baseUrl, () => connection.token);
	});

	const queryClient = useQueryClient();

	onMount(() => {
		void hub.start();
		// Back from the background or a hidden tab: reconnect what is down, check what says it is up (spec 21 §6.4, D44).
		const stopResume = followResume(hub, {
			document,
			window,
			bridge: getBridge(),
			now: () => Date.now()
		});
		// Events may have been missed while disconnected: everything on screen is fetched again (D44).
		const stopRefetch = hub.onResynced(() => {
			void queryClient.invalidateQueries();
			speechStatus.invalidate();
		});
		const stopInbox = inbox.start(hub);
		// Live avatars: agent states and one-shot reactions (spec 23 §6.2).
		const stopLife = agentLife.start(hub);
		// Appearance, chat and layout preferences live on the server and follow other clients' changes (spec 20).
		const stopPreferences = preferences.start(hub);
		const stopLayout = layout.start(hub);
		const stopHome = homePreference.start(hub);
		// An app-wide home theme's tokens (spec 26 §6.7).
		const stopAppTheme = appTheme.start(hub);
		// Native apps show a local notification while their window is in the background (spec 21 §6.4).
		const stopNotify = hub.on<NotificationEventData>('notification.created', (event) => {
			void notifyWhenUnfocused(getBridge(), document, event.data);
		});
		return () => {
			stopResume();
			stopRefetch();
			stopInbox();
			stopLife();
			stopPreferences();
			stopLayout();
			stopHome();
			stopAppTheme();
			stopNotify();
			// Outside the app's pages (/connect) nothing is pending for this server.
			getBridge()
				.setBadgeCount(0)
				.catch(() => {});
			void hub.stop();
		};
	});

	$effect(() => preferences.apply());
	$effect(() => appTheme.update(mode.current === 'dark'));
	// The system bars follow the painted background (after mode-watcher and the app theme have applied).
	$effect(() => {
		void mode.current;
		void appTheme.applied;
		const frame = requestAnimationFrame(() => appTheme.syncThemeColor(getBridge()));
		return () => cancelAnimationFrame(frame);
	});

	// The app icon badge shows the pending approvals and questions (spec 19 §5.6).
	$effect(() => {
		getBridge()
			.setBadgeCount(inbox.pending)
			.catch(() => {});
	});

	async function signOut() {
		await api.POST('/api/auth/logout');
		clearMessageDrafts();
		await hub.stop();
		await goto('/login', { invalidateAll: true });
	}
</script>

<AppShell status={hub.status} onsignout={signOut}>
	<AppUpdateBanner />
	<NewBuildBanner />
	<ServerUpdateNotice />
	{@render children()}
</AppShell>
