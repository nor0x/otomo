<script lang="ts">
	import { Check } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import Card from '#lib/components/ui/card.svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { expressionFor } from '#lib/avatars/expression.ts';
	import {
		accents,
		avatarMotions,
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
	// the server and shows in all open clients.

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

	function save(change: Partial<Appearance>) {
		preferences.update(change).then(
			() => toast.success(t('settings.saved'), { id: 'appearance-saved' }),
			() => toast.error(preferences.appearanceDoc.error ?? t('settings.saveFailed'))
		);
	}
</script>

<Card class="flex flex-col gap-6 p-5" data-testid="appearance-settings">
	<h2 class="text-base font-semibold">{t('settings.appearance')}</h2>

	<fieldset class="flex flex-col gap-2">
		<legend class="mb-2 text-sm font-medium">{t('settings.theme')}</legend>
		<div class="flex flex-wrap gap-2">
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

	<fieldset class="flex flex-col gap-2">
		<legend class="mb-2 text-sm font-medium">{t('settings.accent')}</legend>
		<div class="flex flex-wrap gap-2">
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
		</div>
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
