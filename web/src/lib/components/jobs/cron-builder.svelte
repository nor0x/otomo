<script lang="ts">
	import { untrack } from 'svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import {
		clock,
		cronOf,
		cronPresetKinds,
		parseClock,
		presetOf,
		previewCron,
		type CronPresetKind
	} from '#lib/api/jobs.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { formatInZone, weekdayName } from './describe.ts';

	// Cron builder (spec 16 §7): presets or a raw expression, a time zone, and the next five occurrences.

	let {
		expression = $bindable(),
		timeZone = $bindable(),
		id
	}: { expression: string; timeZone: string | null; id: string } = $props();

	const initial = untrack(() => presetOf(expression));
	let kind = $state<CronPresetKind>(initial.kind);
	let hour = $state('hour' in initial ? initial.hour : 8);
	let minute = $state('minute' in initial ? initial.minute : 0);
	let day = $state(initial.kind === 'weekly' ? initial.day : 1);
	let raw = $state(untrack(() => expression));
	let zone = $state(untrack(() => timeZone ?? ''));

	const zones: string[] = (() => {
		try {
			return Intl.supportedValuesOf('timeZone');
		} catch {
			return [];
		}
	})();

	const built = $derived(
		kind === 'hourly'
			? cronOf({ kind, minute })
			: kind === 'weekly'
				? cronOf({ kind, day, hour, minute })
				: kind === 'custom'
					? cronOf({ kind, expression: raw })
					: cronOf({ kind, hour, minute })
	);

	$effect(() => {
		expression = built;
	});
	$effect(() => {
		timeZone = zone.trim() || null;
	});

	// Debounced preview of the next occurrences.
	let previewed = $state({ expression: untrack(() => built), zone: untrack(() => zone.trim()) });
	$effect(() => {
		const next = { expression: built, zone: zone.trim() };
		const timer = setTimeout(() => (previewed = next), 300);
		return () => clearTimeout(timer);
	});
	const preview = createQuery(() => ({
		queryKey: ['jobs', 'preview-cron', previewed.expression, previewed.zone] as const,
		queryFn: () => previewCron(previewed.expression, previewed.zone || null),
		enabled: previewed.expression.length > 0,
		retry: false
	}));

	function setTime(value: string) {
		const parsed = parseClock(value);
		if (parsed) {
			hour = parsed.hour;
			minute = parsed.minute;
		}
	}

	function choose(next: CronPresetKind) {
		if (next === 'custom') raw = built;
		kind = next;
	}
</script>

<div class="flex flex-col gap-3" data-testid="cron-builder">
	<div class="grid gap-3 sm:grid-cols-2">
		<div class="flex flex-col gap-1.5">
			<Label for="{id}-preset">{t('jobs.cron.repeat')}</Label>
			<select
				id="{id}-preset"
				class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
				value={kind}
				onchange={(e) => choose(e.currentTarget.value as CronPresetKind)}
			>
				{#each cronPresetKinds as option (option)}
					<option value={option}>{t(`jobs.cron.preset.${option}` as MessageKey)}</option>
				{/each}
			</select>
		</div>
		{#if kind === 'hourly'}
			<div class="flex flex-col gap-1.5">
				<Label for="{id}-minute">{t('jobs.cron.minute')}</Label>
				<Input
					id="{id}-minute"
					type="number"
					min="0"
					max="59"
					value={minute}
					oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
						const value = Number(e.currentTarget.value);
						if (Number.isInteger(value) && value >= 0 && value < 60) minute = value;
					}}
				/>
			</div>
		{:else if kind === 'custom'}
			<div class="flex flex-col gap-1.5">
				<Label for="{id}-raw">{t('jobs.cron.expression')}</Label>
				<Input
					id="{id}-raw"
					class="font-mono"
					bind:value={raw}
					placeholder="0 8 * * 1-5"
					spellcheck="false"
					autocomplete="off"
				/>
			</div>
		{:else}
			<div class="flex gap-3">
				{#if kind === 'weekly'}
					<div class="flex flex-1 flex-col gap-1.5">
						<Label for="{id}-day">{t('jobs.cron.day')}</Label>
						<select
							id="{id}-day"
							class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
							bind:value={day}
						>
							{#each [1, 2, 3, 4, 5, 6, 0] as d (d)}<option value={d}>
									{weekdayName(d)}
								</option>{/each}
						</select>
					</div>
				{/if}
				<div class="flex flex-1 flex-col gap-1.5">
					<Label for="{id}-time">{t('jobs.cron.time')}</Label>
					<Input
						id="{id}-time"
						type="time"
						value={clock(hour, minute)}
						onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
							setTime(e.currentTarget.value)}
					/>
				</div>
			</div>
		{/if}
	</div>
	<div class="flex flex-col gap-1.5">
		<Label for="{id}-zone">{t('jobs.cron.zone')}</Label>
		<Input
			id="{id}-zone"
			list="{id}-zones"
			bind:value={zone}
			placeholder={t('jobs.cron.zonePlaceholder')}
			autocomplete="off"
		/>
		<datalist id="{id}-zones">
			{#each zones as z (z)}<option value={z}></option>{/each}
		</datalist>
	</div>
	<div class="rounded-md bg-muted/50 p-3 text-sm" data-testid="cron-preview">
		{#if preview.isError}
			<p role="alert" class="text-destructive">{preview.error?.message}</p>
		{:else if preview.data}
			<p class="mb-1 text-xs text-muted-foreground">
				{t('jobs.cron.next', { zone: preview.data.timeZone })}
			</p>
			<ul class="flex flex-col gap-0.5 font-mono text-xs">
				{#each preview.data.occurrences as at (at)}
					<li>
						{formatInZone(at, preview.data.timeZone)}
					</li>
				{:else}
					<li>{t('jobs.cron.never')}</li>
				{/each}
			</ul>
		{:else}
			<p class="text-muted-foreground">{t('common.loading')}</p>
		{/if}
	</div>
</div>
