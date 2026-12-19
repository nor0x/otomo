<script lang="ts">
	import { Check, Pipette } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import Card from '#lib/components/ui/card.svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { expressionFor } from '#lib/avatars/expression.ts';
	import { takesOutline } from '#lib/avatars/look.ts';
	import type { AppTheme } from '#lib/api/home.ts';
	import { appTheme } from '#lib/home/app-theme.svelte.ts';
	import {
		accentHue,
		accents,
		avatarLooks,
		avatarMotions,
		hexHue,
		isCustomAccent,
		codeThemes,
		fontSizes,
		preferences,
		type Accent,
		type Appearance,
		type ChatWidth,
		type Density,
		type ThemeMode
	} from '#lib/state/preferences.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Settings → Appearance (spec 20 §6.1, spec 19 UI-01). Every choice saves at once to the appearance preference on
	// the server and shows in all open clients. The app theme (spec 26 §6.7) offers the home themes the server lists as
	// qualifying; while one applies, it sets the colors (the accent is off) and a one-scheme theme sets the mode. A custom
	// accent is any color; the palette takes its hue (spec 20 §4.1). The avatar look is avatomo's look (spec 23 §6.3).

	const themes: ThemeMode[] = ['light', 'dark', 'system'];
	const densities: Density[] = ['comfortable', 'compact'];
	const widths: ChatWidth[] = ['narrow', 'normal', 'wide'];
	const accentNames = Object.keys(accents) as Accent[];
	// The preview waits for an answer: it follows the cursor when lively, looks at the viewer when calm.
	const previewExpression = expressionFor({ status: 'WaitingForInput' });

	const segment = 'rounded-md border px-3 py-1.5 text-sm transition-colors';
	const selected = 'border-primary bg-accent text-accent-foreground';
	const selectClass = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';

	const a = $derived(preferences.appearance);
	const custom = $derived(isCustomAccent(a.accent) ? a.accent : null);
	// The color input's value; a preset shows its own swatch color as the starting point.
	const customValue = $derived(custom ?? '#7c3aed');

	/** Shows a color while the picker is open; it is saved when the picker closes. */
	function previewAccent(hex: string) {
		document.documentElement.style.setProperty('--accent-hue', String(hexHue(hex)));
	}
	// The built-in default theme is the "Default" choice (null).
	const appThemes = $derived(
		(appTheme.themes ?? []).filter((theme) => theme.ref !== 'otomo/otomo#default')
	);
	const chosen = $derived(appThemes.find((theme) => theme.ref === a.appTheme) ?? null);
	const forcedScheme = $derived(
		chosen && (chosen.theme.scheme === 'light' || chosen.theme.scheme === 'dark')
			? chosen.theme.scheme
			: null
	);

	/** Three colors of a theme for its swatch, in the scheme it shows now. */
	function swatch(theme: AppTheme): string[] {
		const dark =
			theme.theme.scheme === 'dark' ||
			(theme.theme.scheme !== 'light' && document.documentElement.classList.contains('dark'));
		const tokens =
			(dark ? (theme.theme.dark ?? theme.theme.light) : (theme.theme.light ?? theme.theme.dark)) ??
			{};
		return [
			tokens.background ?? 'var(--background)',
			tokens.primary ?? 'var(--primary)',
			tokens.foreground ?? 'var(--foreground)'
		];
	}

	function save(change: Partial<Appearance>) {
		preferences.update(change).then(
			() => toast.success(t('settings.saved'), { id: 'appearance-saved' }),
			() => toast.error(preferences.appearanceDoc.error ?? t('settings.saveFailed'))
		);
	}
</script>

<Card class="flex flex-col gap-6 p-5" data-testid="appearance-settings">
	<h2 class="text-base font-semibold">{t('settings.appearance')}</h2>

	<fieldset class="flex flex-col gap-2" disabled={forcedScheme !== null}>
		<legend class="mb-2 text-sm font-medium">{t('settings.theme')}</legend>
		{#if chosen && forcedScheme}
			<p class="text-xs text-muted-foreground" data-testid="theme-mode-note">
				{t(`settings.appTheme.schemeNote.${forcedScheme}`, { theme: chosen.title })}
			</p>
		{/if}
		<div class={cn('flex flex-wrap gap-2', forcedScheme && 'opacity-50')}>
			{#each themes as theme (theme)}
				<button
					type="button"
					class={cn(segment, a.theme === theme && selected)}
					aria-pressed={a.theme === theme}
					data-testid="theme-{theme}"
					onclick={() => save({ theme })}
				>
					{t(`settings.theme.${theme}`)}
				</button>
			{/each}
		</div>
	</fieldset>

	<fieldset class="flex flex-col gap-2" data-testid="app-theme-settings">
		<legend class="mb-2 text-sm font-medium">{t('settings.appTheme')}</legend>
		<div class="flex flex-wrap gap-2">
			<button
				type="button"
				class={cn(segment, a.appTheme === null && selected)}
				aria-pressed={a.appTheme === null}
				data-testid="app-theme-default"
				onclick={() => save({ appTheme: null })}
			>
				{t('settings.appTheme.default')}
			</button>
			{#each appThemes as theme (theme.ref)}
				<button
					type="button"
					class={cn(segment, 'flex items-center gap-2', a.appTheme === theme.ref && selected)}
					aria-pressed={a.appTheme === theme.ref}
					title={theme.ref}
					data-testid="app-theme-option"
					data-ref={theme.ref}
					onclick={() => save({ appTheme: theme.ref })}
				>
					<span class="flex overflow-hidden rounded-sm border" aria-hidden="true">
						{#each swatch(theme) as color, i (i)}
							<span class="size-3.5" style:background-color={color}></span>
						{/each}
					</span>
					<span>{theme.title}</span>
					<span class="text-xs text-muted-foreground">{theme.packTitle}</span>
				</button>
			{/each}
		</div>
		<p class="text-xs text-muted-foreground">
			{appThemes.length ? t('settings.appTheme.hint') : t('settings.appTheme.none')}
		</p>
		{#if a.appTheme && !chosen && appTheme.themes}
			<p class="text-xs text-status-waiting" data-testid="app-theme-unavailable">
				{t('settings.appTheme.unavailable', { theme: a.appTheme })}
			</p>
		{/if}
	</fieldset>

	<fieldset class="flex flex-col gap-2" disabled={chosen !== null}>
		<legend class="mb-2 text-sm font-medium">{t('settings.accent')}</legend>
		{#if chosen}
			<p class="text-xs text-muted-foreground" data-testid="accent-note">
				{t('settings.appTheme.accentNote', { theme: chosen.title })}
			</p>
		{/if}
		<div class={cn('flex flex-wrap gap-2', chosen && 'opacity-50')}>
			{#each accentNames as accent (accent)}
				<button
					type="button"
					class="flex size-8 items-center justify-center rounded-full text-white ring-offset-2 ring-offset-background"
					class:ring-2={a.accent === accent}
					style:background-color="oklch(0.6 0.18 {accents[accent]})"
					style:--tw-ring-color="oklch(0.6 0.18 {accents[accent]})"
					aria-label={accent}
					aria-pressed={a.accent === accent}
					data-testid="accent-{accent}"
					onclick={() => save({ accent })}
				>
					{#if a.accent === accent}<Check class="size-4" />{/if}
				</button>
			{/each}
			<span
				class="relative flex size-8 items-center justify-center rounded-full text-white ring-offset-2 ring-offset-background focus-within:ring-2"
				class:ring-2={custom !== null}
				style:background={custom
					? `oklch(0.6 0.18 ${accentHue(custom)})`
					: 'conic-gradient(from 0deg, oklch(0.65 0.18 0), oklch(0.65 0.18 90), oklch(0.65 0.18 180), oklch(0.65 0.18 270), oklch(0.65 0.18 360))'}
				style:--tw-ring-color={custom ? `oklch(0.6 0.18 ${accentHue(custom)})` : undefined}
				title={t('settings.accent.custom')}
			>
				{#if custom}<Check class="size-4" />{:else}<Pipette class="size-4" />{/if}
				<input
					type="color"
					class="absolute inset-0 size-full cursor-pointer rounded-full opacity-0"
					value={customValue}
					aria-label={t('settings.accent.custom')}
					data-testid="accent-custom"
					oninput={(e) => previewAccent(e.currentTarget.value)}
					onchange={(e) => save({ accent: e.currentTarget.value.toLowerCase() as `#${string}` })}
				/>
			</span>
		</div>
		{#if custom}
			<p class="text-xs text-muted-foreground" data-testid="accent-custom-hint">
				{custom} · {t('settings.accent.customHint')}
			</p>
		{/if}
	</fieldset>

	<fieldset class="flex flex-col gap-2">
		<legend class="mb-2 text-sm font-medium">{t('settings.density')}</legend>
		<div class="flex flex-wrap gap-2">
			{#each densities as density (density)}
				<button
					type="button"
					class={cn(segment, a.density === density && selected)}
					aria-pressed={a.density === density}
					data-testid="density-{density}"
					onclick={() => save({ density })}
				>
					{t(`settings.density.${density}`)}
				</button>
			{/each}
		</div>
	</fieldset>

	<fieldset class="flex flex-col gap-2">
		<legend class="mb-2 text-sm font-medium">{t('settings.chatWidth')}</legend>
		<div class="flex flex-wrap gap-2">
			{#each widths as width (width)}
				<button
					type="button"
					class={cn(segment, a.chatWidth === width && selected)}
					aria-pressed={a.chatWidth === width}
					data-testid="chat-width-{width}"
					onclick={() => save({ chatWidth: width })}
				>
					{t(`settings.chatWidth.${width}`)}
				</button>
			{/each}
		</div>
	</fieldset>

	<fieldset class="flex flex-col gap-2">
		<legend class="mb-2 text-sm font-medium">{t('settings.avatarMotion')}</legend>
		<div class="flex flex-wrap items-center gap-4">
			<div class="flex flex-wrap gap-2">
				{#each avatarMotions as motion (motion)}
					<button
						type="button"
						class={cn(segment, a.avatarMotion === motion && selected)}
						aria-pressed={a.avatarMotion === motion}
						data-testid="avatar-motion-{motion}"
						onclick={() => save({ avatarMotion: motion })}
					>
						{t(`settings.avatarMotion.${motion}`)}
					</button>
				{/each}
			</div>
			<div data-testid="avatar-motion-preview">
				<AgentAvatar seed="otomo" size={56} expression={previewExpression} interactive />
			</div>
		</div>
		<p class="text-xs text-muted-foreground">{t(`settings.avatarMotion.${a.avatarMotion}.hint`)}</p>
	</fieldset>

	<fieldset class="flex flex-col gap-2" data-testid="avatar-look-settings">
		<legend class="mb-2 text-sm font-medium">{t('settings.avatarLook')}</legend>
		<div class="flex flex-wrap gap-2">
			{#each avatarLooks as look (look)}
				<button
					type="button"
					class={cn(segment, 'flex items-center gap-2', a.avatarLook === look && selected)}
					aria-pressed={a.avatarLook === look}
					data-testid="avatar-look-{look}"
					onclick={() => save({ avatarLook: look })}
				>
					<AgentAvatar seed="otomo" size={28} mode="static" {look} />
					{t(`settings.avatarLook.${look}`)}
				</button>
			{/each}
		</div>
		<p class="text-xs text-muted-foreground">{t(`settings.avatarLook.${a.avatarLook}.hint`)}</p>
		<label
			class={cn(
				'mt-1 flex items-center gap-2 text-sm font-medium',
				!takesOutline(a.avatarLook) && 'opacity-50'
			)}
		>
			<input
				type="checkbox"
				class="accent-primary"
				data-testid="avatar-outline"
				checked={a.avatarOutline}
				disabled={!takesOutline(a.avatarLook)}
				aria-describedby="avatar-outline-hint"
				onchange={(e) => save({ avatarOutline: e.currentTarget.checked })}
			/>
			{t('settings.avatarOutline')}
		</label>
		<p id="avatar-outline-hint" class="text-xs text-muted-foreground">
			{t(takesOutline(a.avatarLook) ? 'settings.avatarOutline.hint' : 'settings.avatarOutline.own')}
		</p>
	</fieldset>

	<div class="flex flex-wrap gap-6">
		<div class="flex flex-col gap-1.5">
			<label for="appearance-font" class="text-sm font-medium">{t('settings.fontSize')}</label>
			<select
				id="appearance-font"
				class={selectClass}
				value={a.fontSize}
				onchange={(e) => save({ fontSize: Number(e.currentTarget.value) })}
			>
				{#each Array.from({ length: fontSizes.max - fontSizes.min + 1 }, (_, i) => fontSizes.min + i) as size (size)}
					<option value={size}>{size} px</option>
				{/each}
			</select>
		</div>
		<div class="flex flex-col gap-1.5">
			<label for="appearance-code" class="text-sm font-medium">{t('settings.codeTheme')}</label>
			<select
				id="appearance-code"
				class={selectClass}
				value={a.codeTheme}
				onchange={(e) => save({ codeTheme: e.currentTarget.value as (typeof codeThemes)[number] })}
			>
				{#each codeThemes as theme (theme)}
					<option value={theme}>
						{theme === 'github' ? t('settings.codeTheme.auto') : theme}
					</option>
				{/each}
			</select>
		</div>
	</div>
</Card>
