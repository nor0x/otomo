<script lang="ts">
	import { Check } from '@lucide/svelte';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import {
		accents,
		preferences,
		type Accent,
		type Density,
		type ThemeMode
	} from '#lib/state/preferences.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	const themes: ThemeMode[] = ['light', 'dark', 'system'];
	const densities: Density[] = ['comfortable', 'compact'];
	const accentNames = Object.keys(accents) as Accent[];

	const segment = 'rounded-md border px-3 py-1.5 text-sm transition-colors';
	const selected = 'border-primary bg-accent text-accent-foreground';
</script>

<PageHeader title={t('settings.title')} />

<div class="mx-auto flex max-w-3xl flex-col gap-4 p-4 sm:p-6">
	<Card class="flex flex-col gap-6 p-5">
		<h2 class="text-base font-semibold">{t('settings.appearance')}</h2>

		<fieldset class="flex flex-col gap-2">
			<legend class="mb-2 text-sm font-medium">{t('settings.theme')}</legend>
			<div class="flex flex-wrap gap-2">
				{#each themes as theme (theme)}
					<button
						type="button"
						class={cn(segment, preferences.theme === theme && selected)}
						aria-pressed={preferences.theme === theme}
						data-testid="theme-{theme}"
						onclick={() => (preferences.theme = theme)}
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
						class:ring-2={preferences.accent === accent}
						style:background-color="oklch(0.6 0.18 {accents[accent]})"
						style:--tw-ring-color="oklch(0.6 0.18 {accents[accent]})"
						aria-label={accent}
						aria-pressed={preferences.accent === accent}
						data-testid="accent-{accent}"
						onclick={() => preferences.update({ accent })}
					>
						{#if preferences.accent === accent}<Check class="size-4" />{/if}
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
						class={cn(segment, preferences.density === density && selected)}
						aria-pressed={preferences.density === density}
						onclick={() => preferences.update({ density })}
					>
						{t(`settings.density.${density}`)}
					</button>
				{/each}
			</div>
		</fieldset>
	</Card>
</div>
