<script lang="ts">
	import { untrack } from 'svelte';
	import { Shuffle } from '@lucide/svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import AgentAvatar from './agent-avatar.svelte';
	import type { ReactionBatch } from './agent-life.svelte.ts';
	import type { AvatomoMood } from './avatomo.ts';
	import { isValidSeed, newSeed } from './seeds.ts';

	// The avatar picker (spec 23 §7.5): the current face in the middle of a 3 × 3 grid, eight new seeds around it,
	// "Shuffle" for eight more; the chosen face shows five moods; "Use a seed" takes a typed one.

	let {
		seed = $bindable(),
		agentId = null
	}: {
		/** The chosen seed; the face in the middle when the picker opens. */
		seed: string;
		agentId?: string | null;
	} = $props();

	const moods = [
		'neutral',
		'happy',
		'thinking',
		'alert',
		'sleep'
	] as const satisfies readonly AvatomoMood[];
	const pickerId = $props.id();

	// The face the picker opened with stays in the middle.
	const center = untrack(() => seed);
	let around = $state(eightSeeds());
	const grid = $derived([...around.slice(0, 4), center, ...around.slice(4)]);
	let joy = $state<{ seed: string; batch: ReactionBatch } | null>(null);
	let typed = $state('');
	const typedValid = $derived(isValidSeed(typed.trim()));

	function eightSeeds(): string[] {
		return Array.from({ length: 8 }, () => newSeed());
	}

	function pick(choice: string) {
		seed = choice;
		joy = {
			seed: choice,
			batch: {
				id: (joy?.batch.id ?? 0) + 1,
				items: [{ emote: { mood: 'happy', ms: 1500 }, react: 'jump' }]
			}
		};
	}

	function useTyped(event: SubmitEvent) {
		event.preventDefault();
		if (typedValid) pick(typed.trim());
	}
</script>

<div class="flex flex-col gap-4" data-testid="avatar-picker">
	<div class="flex flex-col items-center gap-3">
		<div
			class="grid grid-cols-3 gap-2"
			role="radiogroup"
			aria-label={t('avatars.picker.faces')}
			data-testid="avatar-grid"
		>
			{#each grid as option, i (`${i}:${option}`)}
				<button
					type="button"
					role="radio"
					aria-checked={seed === option}
					aria-label={t('avatars.picker.face', { number: i + 1 })}
					class={cn(
						'rounded-xl border-2 border-transparent p-1 transition-colors hover:bg-muted',
						seed === option && 'border-primary bg-accent'
					)}
					data-testid="avatar-option"
					data-seed={option}
					onclick={() => pick(option)}
				>
					<AgentAvatar seed={option} size={56} reaction={joy?.seed === option ? joy.batch : null} />
				</button>
			{/each}
		</div>
		<Button
			variant="outline"
			size="sm"
			onclick={() => (around = eightSeeds())}
			data-testid="avatar-shuffle"
		>
			<Shuffle />{t('avatars.picker.shuffle')}
		</Button>
	</div>

	<div class="flex flex-col items-center gap-1.5">
		<span class="text-xs text-muted-foreground">{t('avatars.picker.moods')}</span>
		<ul class="flex gap-2" data-testid="avatar-moods">
			{#each moods as mood (mood)}
				<li>
					<AgentAvatar
						{seed}
						{agentId}
						size={36}
						mode="static"
						expression={{ mood, gaze: 'none', talking: false, dimmed: false }}
						label={t(`avatars.mood.${mood}`)}
					/>
				</li>
			{/each}
		</ul>
	</div>

	<details class="rounded-md border px-3 py-2 text-sm">
		<summary class="cursor-pointer text-muted-foreground">{t('avatars.picker.useSeed')}</summary>
		<form class="mt-2 flex items-end gap-2" onsubmit={useTyped}>
			<div class="flex flex-1 flex-col gap-1">
				<label for="{pickerId}-seed" class="text-xs text-muted-foreground">
					{t('avatars.picker.seedLabel')}
				</label>
				<Input
					id="{pickerId}-seed"
					bind:value={typed}
					maxlength={64}
					autocomplete="off"
					spellcheck={false}
					aria-invalid={typed.trim() !== '' && !typedValid}
					aria-describedby="{pickerId}-seed-hint"
					data-testid="avatar-seed-input"
				/>
			</div>
			<Button type="submit" variant="outline" size="sm" disabled={!typedValid}>
				{t('avatars.picker.useSeedButton')}
			</Button>
		</form>
		<p id="{pickerId}-seed-hint" class="mt-1 text-xs text-muted-foreground">
			{typed.trim() !== '' && !typedValid
				? t('avatars.picker.seedInvalid')
				: t('avatars.picker.seedHint')}
		</p>
	</details>
</div>
