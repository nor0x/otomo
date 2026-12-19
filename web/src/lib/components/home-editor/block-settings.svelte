<script lang="ts">
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import type { BlockFrame, GridBlock } from '#lib/home/design.ts';
	import { fieldsOf, fieldText, fieldValue, type Field } from '#lib/home/schema-form.ts';
	import { t } from '#lib/i18n/t.ts';

	// A block's settings (spec 26 §6.4): title, frame, class, height, and its options as a form generated from the
	// option schema. "Apply" hands the change to the grid editor, which keeps it in its undo history.

	let {
		block = $bindable(),
		schema,
		onapply
	}: {
		/** The block being edited; null closes the dialog. */
		block: GridBlock | null;
		/** The block's option schema (built-in or a script block's manifest); null: options as JSON. */
		schema: unknown;
		onapply: (id: string, patch: Partial<GridBlock>) => void;
	} = $props();

	const selectClass = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
	const frames: BlockFrame[] = ['card', 'bare', 'none'];

	const fields = $derived<Field[]>(
		schema
			? fieldsOf(schema)
			: [{ name: '', label: t('homeEditor.block.optionsJson'), kind: 'json' }]
	);

	let title = $state('');
	let frame = $state<BlockFrame>('card');
	let className = $state('');
	let auto = $state(false);
	let texts = $state<Record<string, string>>({});
	let checks = $state<Record<string, boolean>>({});
	let multi = $state<Record<string, string[]>>({});
	let error = $state<string | null>(null);

	// Fills the form when a block opens.
	let shown: string | null = null;
	$effect(() => {
		if (!block || block.id === shown) {
			if (!block) shown = null;
			return;
		}
		shown = block.id;
		title = block.title ?? '';
		frame = block.frame;
		className = block.class ?? '';
		auto = block.h === 'auto';
		error = null;
		const options = block.options;
		texts = {};
		checks = {};
		multi = {};
		for (const field of fields) {
			const value = field.name ? options[field.name] : options;
			if (field.kind === 'boolean') checks[field.name] = (value ?? field.default ?? false) === true;
			else if (field.kind === 'multi')
				multi[field.name] = Array.isArray(value) ? value.map(String) : [];
			else
				texts[field.name] = fieldText(
					field,
					field.name ? value : Object.keys(options).length ? value : undefined
				);
		}
	});

	function apply(event: SubmitEvent) {
		event.preventDefault();
		if (!block) return;
		let options: Record<string, unknown> = {};
		try {
			for (const field of fields) {
				let value: unknown;
				if (field.kind === 'boolean') value = checks[field.name];
				else if (field.kind === 'multi')
					value = multi[field.name]?.length ? multi[field.name] : undefined;
				else value = fieldValue(field, texts[field.name] ?? '');
				if (!field.name) {
					options = value && typeof value === 'object' ? (value as Record<string, unknown>) : {};
				} else if (value !== undefined) options[field.name] = value;
			}
		} catch {
			error = t('homeEditor.block.invalidJson');
			return;
		}
		onapply(block.id, {
			title: title.trim() || undefined,
			frame,
			class: className.trim() || undefined,
			h: auto ? 'auto' : block.h === 'auto' ? 2 : block.h,
			options
		});
		block = null;
	}

	function toggle(name: string, choice: string, on: boolean) {
		const current = multi[name] ?? [];
		multi[name] = on ? [...current, choice] : current.filter((c) => c !== choice);
	}
</script>

<Dialog
	bind:open={() => block !== null, (open) => (!open ? (block = null) : undefined)}
	title={t('homeEditor.block.title')}
	class="max-h-[80vh] overflow-y-auto"
>
	{#if block}
		<form class="flex flex-col gap-4 p-5" onsubmit={apply} data-testid="home-block-settings">
			<h2 class="text-base font-semibold">
				{t('homeEditor.block.heading', { type: block.type })}
			</h2>
			<div class="grid gap-3 sm:grid-cols-2">
				<div class="flex flex-col gap-1.5">
					<Label for="block-title">{t('homeEditor.block.blockTitle')}</Label>
					<Input id="block-title" bind:value={title} maxlength={100} />
				</div>
				<div class="flex flex-col gap-1.5">
					<Label for="block-frame">{t('homeEditor.block.frame')}</Label>
					<select id="block-frame" class={selectClass} bind:value={frame}>
						{#each frames as value (value)}
							<option {value}>{t(`homeEditor.block.frame.${value}`)}</option>
						{/each}
					</select>
				</div>
				<div class="flex flex-col gap-1.5">
					<Label for="block-class">{t('homeEditor.block.class')}</Label>
					<Input id="block-class" bind:value={className} maxlength={80} pattern="[a-z0-9_ \-]*" />
				</div>
				<label class="flex items-center gap-2 self-end pb-2 text-sm">
					<input type="checkbox" bind:checked={auto} />
					{t('homeEditor.block.autoHeight')}
				</label>
			</div>

			{#if fields.length}
				<fieldset class="flex flex-col gap-3 border-t pt-3">
					<legend class="pt-3 text-sm font-medium">{t('homeEditor.block.options')}</legend>
					{#each fields as field (field.name)}
						{@const id = `block-option-${field.name || 'json'}`}
						<div class="flex flex-col gap-1.5">
							{#if field.kind === 'boolean'}
								<label class="flex items-center gap-2 text-sm">
									<input type="checkbox" bind:checked={checks[field.name]} />
									{field.label}
								</label>
							{:else if field.kind === 'multi'}
								<span class="text-sm font-medium">{field.label}</span>
								<span class="flex flex-wrap gap-3">
									{#each field.choices ?? [] as choice (choice)}
										<label class="flex items-center gap-1.5 text-sm">
											<input
												type="checkbox"
												checked={multi[field.name]?.includes(choice)}
												onchange={(e) => toggle(field.name, choice, e.currentTarget.checked)}
											/>
											{choice}
										</label>
									{/each}
								</span>
							{:else}
								<Label for={id}>{field.label}</Label>
								{#if field.kind === 'select'}
									<select {id} class={selectClass} bind:value={texts[field.name]}>
										<option value="">{t('homeEditor.block.default')}</option>
										{#each field.choices ?? [] as choice (choice)}
											<option value={choice}>{choice}</option>
										{/each}
									</select>
								{:else if field.kind === 'json'}
									<textarea
										{id}
										class="min-h-24 rounded-md border border-input bg-surface p-2 font-mono text-xs"
										bind:value={texts[field.name]}></textarea>
								{:else}
									<Input
										{id}
										type={field.kind === 'number' ? 'number' : 'text'}
										min={field.min}
										max={field.max}
										bind:value={texts[field.name]}
									/>
								{/if}
							{/if}
							{#if field.description}
								<p class="text-xs text-muted-foreground">{field.description}</p>
							{/if}
						</div>
					{/each}
				</fieldset>
			{/if}

			{#if error}
				<p class="text-sm text-destructive" role="alert">{error}</p>
			{/if}
			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (block = null)}>{t('common.cancel')}</Button>
				<Button type="submit" data-testid="home-block-apply">{t('homeEditor.block.apply')}</Button>
			</div>
		</form>
	{/if}
</Dialog>
