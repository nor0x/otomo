<script lang="ts">
	import { invalidateAll } from '$app/navigation';
	import { page } from '$app/state';
	import Card from '#lib/components/ui/card.svelte';
	import EngineStatus from '#lib/components/sandbox/engine-status.svelte';
	import TemplatesSettings from '#lib/components/sandbox/templates-settings.svelte';
	import { session } from '#lib/state/session.svelte.ts';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import DiagnosticsOverview from '#lib/components/settings/diagnostics-overview.svelte';
	import DiagnosticsTasks from '#lib/components/settings/diagnostics-tasks.svelte';
	import AppearanceSettings from '#lib/components/settings/appearance-settings.svelte';
	import HomeSettings from '#lib/components/settings/home-settings.svelte';
	import GeneralSettings from '#lib/components/settings/general-settings.svelte';
	import ChatSettings from '#lib/components/settings/chat-settings.svelte';
	import SpeechSettings from '#lib/components/settings/speech-settings.svelte';
	import LayoutSettings from '#lib/components/settings/layout-settings.svelte';
	import SlashCommandsSettings from '#lib/components/settings/slash-commands-settings.svelte';
	import SecretsSettings from '#lib/components/settings/secrets-settings.svelte';
	import BackupSettings from '#lib/components/settings/backup-settings.svelte';
	import AboutSettings from '#lib/components/settings/about-settings.svelte';
	import NotificationSettings from '#lib/components/settings/notification-settings.svelte';
	import DeviceSettings from '#lib/components/settings/device-settings.svelte';
	import DevicesSettings from '#lib/components/settings/devices-settings.svelte';
	import PasskeysSettings from '#lib/components/settings/passkeys-settings.svelte';
	import { getBridge } from '#lib/native/index.ts';
	import ProvidersSettings from '#lib/components/providers/providers-settings.svelte';
	import McpServersSettings from '#lib/components/mcp/mcp-servers-settings.svelte';
	import UseFromOtherApps from '#lib/components/mcp/use-from-other-apps.svelte';
	import OutputTypesSettings from '#lib/components/outputs/output-types-settings.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Sections live at /settings/<section> in the order of spec 20 §6.1; /settings shows General.
	const allSections: {
		id: string;
		href: string;
		label: MessageKey;
		mcp?: boolean;
		native?: boolean;
	}[] = [
		{ id: 'general', href: '/settings', label: 'settings.general' },
		{ id: 'appearance', href: '/settings/appearance', label: 'settings.appearance' },
		{ id: 'home', href: '/settings/home', label: 'settings.home' },
		{ id: 'chat', href: '/settings/chat', label: 'settings.chat' },
		{ id: 'speech', href: '/settings/speech', label: 'settings.speech' },
		{ id: 'layout', href: '/settings/layout', label: 'settings.layout' },
		{ id: 'notifications', href: '/settings/notifications', label: 'settings.notifications' },
		// The native app's own settings on this device (spec 21 NA-09); not in the browser.
		{ id: 'device', href: '/settings/device', label: 'settings.device', native: true },
		{ id: 'providers', href: '/settings/providers', label: 'settings.providers' },
		{ id: 'mcp', href: '/settings/mcp', label: 'settings.mcp', mcp: true },
		{ id: 'other-apps', href: '/settings/other-apps', label: 'settings.otherApps', mcp: true },
		{ id: 'output-types', href: '/settings/output-types', label: 'settings.outputTypes' },
		{ id: 'slash-commands', href: '/settings/slash-commands', label: 'settings.commands' },
		{ id: 'secrets', href: '/settings/secrets', label: 'settings.secrets' },
		{ id: 'sign-in', href: '/settings/sign-in', label: 'settings.signIn' },
		{ id: 'devices', href: '/settings/devices', label: 'settings.devices' },
		{ id: 'backup', href: '/settings/backup', label: 'settings.backup' },
		{ id: 'sandbox-engine', href: '/settings/sandbox-engine', label: 'settings.sandboxEngine' },
		{
			id: 'sandbox-templates',
			href: '/settings/sandbox-templates',
			label: 'settings.sandboxTemplates'
		},
		{ id: 'diagnostics', href: '/settings/diagnostics', label: 'settings.diagnostics' },
		{ id: 'about', href: '/settings/about', label: 'settings.about' },
		// Not a section: reopens the onboarding wizard (spec 19 §6.4).
		{ id: 'onboarding', href: '/onboarding', label: 'settings.onboarding' }
	];

	// MCP sections show when the server has MCP (spec 13); "This device" only in the native apps.
	const isNative = getBridge().isNative;
	const sections = $derived(
		allSections.filter(
			(s) => (!s.mcp || session.meta?.features.mcp === 'available') && (!s.native || isNative)
		)
	);

	const current = $derived(sections.find((s) => s.id === page.params.section)?.id ?? 'general');
</script>

<PageHeader title={t('settings.title')} />

<div class="mx-auto flex max-w-5xl flex-col gap-4 p-4 sm:p-6 md:flex-row md:gap-6">
	<nav aria-label={t('settings.sections')} class="md:w-56 md:shrink-0">
		<!-- Phones scroll the row sideways; the column never scrolls, a label too long for it wraps. -->
		<ul class="flex gap-1 overflow-x-auto md:flex-col md:overflow-visible">
			{#each sections as section (section.id)}
				<li>
					<a
						href={section.href}
						aria-current={current === section.id ? 'page' : undefined}
						class={cn(
							'block rounded-md px-3 py-1.5 text-sm whitespace-nowrap transition-colors hover:bg-muted md:whitespace-normal',
							current === section.id && 'bg-accent font-medium text-accent-foreground'
						)}
					>
						{t(section.label)}
					</a>
				</li>
			{/each}
		</ul>
	</nav>

	<div class="flex min-w-0 flex-1 flex-col gap-4">
		{#if current === 'notifications'}
			<NotificationSettings />
		{:else if current === 'device'}
			<DeviceSettings />
		{:else if current === 'sign-in'}
			<PasskeysSettings />
		{:else if current === 'devices'}
			<DevicesSettings />
		{:else if current === 'providers'}
			<ProvidersSettings />
		{:else if current === 'mcp'}
			<McpServersSettings />
		{:else if current === 'other-apps'}
			<UseFromOtherApps />
		{:else if current === 'output-types'}
			<OutputTypesSettings />
		{:else if current === 'sandbox-engine'}
			<Card class="flex flex-col gap-4 p-5" data-testid="engine-settings">
				<div class="flex flex-col gap-1">
					<h2 class="text-base font-semibold">{t('settings.sandboxEngine')}</h2>
					<p class="text-sm text-muted-foreground">{t('sandbox.engine.body')}</p>
				</div>
				<EngineStatus
					status={session.meta?.features.sandbox ?? 'unavailable'}
					details
					onchecked={() => invalidateAll()}
				/>
			</Card>
		{:else if current === 'sandbox-templates'}
			<TemplatesSettings />
		{:else if current === 'diagnostics'}
			<DiagnosticsOverview />
			<DiagnosticsTasks />
		{:else if current === 'appearance'}
			<AppearanceSettings />
		{:else if current === 'home'}
			<HomeSettings />
		{:else if current === 'chat'}
			<ChatSettings />
		{:else if current === 'speech'}
			<SpeechSettings />
		{:else if current === 'layout'}
			<LayoutSettings />
		{:else if current === 'slash-commands'}
			<SlashCommandsSettings />
		{:else if current === 'secrets'}
			<SecretsSettings />
		{:else if current === 'backup'}
			<BackupSettings />
		{:else if current === 'about'}
			<AboutSettings />
		{:else}
			<GeneralSettings />
		{/if}
	</div>
</div>
