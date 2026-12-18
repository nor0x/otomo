<script lang="ts">
	import { typeOf, type JsonSchema } from '#lib/api/inputs.ts';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';
	import SchemaForm from './schema-form.svelte';

	/**
	 * A form generated from a JSON Schema object (spec 15 §7): text, number, boolean, enum and date fields, and one
	 * level of nested objects as fieldsets. `values` is mutated in place.
	 */
	let {
		schema,
		values,
		idPrefix,
		missing = []
	}: {
		schema: JsonSchema;
		values: Record<string, unknown>;
		idPrefix: string;
		/** Required fields that are empty, as `name` or `parent.name`. */
		missing?: string[];
	} = $props();

	const fields = $derived(Object.entries(schema.properties ?? {}));

	function label(name: string, field: JsonSchema): string {
		return field.title ?? name;
	}

	function inputType(field: JsonSchema): string {
		const type = typeOf(field);
		if (type === 'number' || type === 'integer') return 'number';
		if (field.format === 'date') return 'date';
		if (field.format === 'date-time') return 'datetime-local';
		if (field.format === 'email') return 'email';
		if (field.format === 'uri') return 'url';
		return 'text';
	}

	function setNumber(name: string, raw: string, integer: boolean) {
		if (raw === '') values[name] = null;
		else values[name] = integer ? Math.trunc(Number(raw)) : Number(raw);
	}

	function scalar(value: unknown): string {
		return typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean'
			? String(value)
			: '';
	}

	function onNumber(name: string, integer: boolean) {
		return (e: Event) => setNumber(name, (e.currentTarget as HTMLInputElement).value, integer);
	}

	function onText(name: string) {
		return (e: Event) => (values[name] = (e.currentTarget as HTMLInputElement).value);
	}

	function nested(name: string): Record<string, unknown> {
		if (!values[name] || typeof values[name] !== 'object') values[name] = {};
		return values[name] as Record<string, unknown>;
	}

	function childMissing(name: string): string[] {
		return missing.filter((m) => m.startsWith(name + '.')).map((m) => m.slice(name.length + 1));
	}
</script>

<div class="flex flex-col gap-3" data-testid="schema-form">
	{#each fields as [name, field] (name)}
		{@const id = `${idPrefix}-${name}`}
		{@const type = typeOf(field)}
		{@const required = schema.required?.includes(name) ?? false}
		{@const invalid = missing.includes(name)}
		{#if type === 'object'}
			<fieldset class="flex flex-col gap-3 rounded-md border p-3">
				<legend class="px-1 text-sm font-medium">{label(name, field)}</legend>
				<SchemaForm
					schema={field}
					values={nested(name)}
					idPrefix={id}
					missing={childMissing(name)}
				/>
			</fieldset>
		{:else if type === 'boolean'}
			<label class="flex items-center gap-2 text-sm" for={id}>
				<input
					{id}
					type="checkbox"
					class="size-4 rounded border-input"
					checked={values[name] === true}
					onchange={(e) => (values[name] = e.currentTarget.checked)}
				/>
				{label(name, field)}
			</label>
		{:else}
			<div class="flex flex-col gap-1.5">
				<Label for={id}>
					{label(name, field)}{#if required}<span class="text-destructive" aria-hidden="true">
							*
						</span>{/if}
				</Label>
				{#if field.enum}
					<select
						{id}
						class="h-9 rounded-md border border-input bg-surface px-3 text-sm shadow-xs"
						aria-invalid={invalid || undefined}
						value={scalar(values[name])}
						onchange={(e) => {
							const picked = field.enum!.find((v) => String(v) === e.currentTarget.value);
							values[name] = picked ?? null;
						}}
					>
						<option value="">{t('input.form.choose')}</option>
						{#each field.enum as option (String(option))}
							<option value={String(option)}>{String(option)}</option>
						{/each}
					</select>
				{:else if type === 'number' || type === 'integer'}
					<Input
						{id}
						type="number"
						step={type === 'integer' ? 1 : 'any'}
						min={field.minimum}
						max={field.maximum}
						aria-invalid={invalid || undefined}
						value={typeof values[name] === 'number' ? values[name] : ''}
						oninput={onNumber(name, type === 'integer')}
					/>
				{:else}
					<Input
						{id}
						type={inputType(field)}
						maxlength={field.maxLength}
						aria-invalid={invalid || undefined}
						value={scalar(values[name])}
						oninput={onText(name)}
					/>
				{/if}
				{#if field.description}
					<p class="text-xs text-muted-foreground">{field.description}</p>
				{/if}
				{#if invalid}
					<p class="text-xs text-destructive">{t('input.form.required')}</p>
				{/if}
			</div>
		{/if}
	{/each}
</div>
