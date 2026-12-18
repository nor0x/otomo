<script lang="ts">
	import { Plus, X } from '@lucide/svelte';
	import type { KeyValueRow, SecretRow } from '#lib/api/mcp.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Name/value rows for env vars and headers. Secret rows never show a stored value: an empty field keeps it.

	let {
		rows = $bindable(),
		label,
		secret = false,
		keyPlaceholder,
		testid
	}: {
		rows: (KeyValueRow | SecretRow)[];
		label: string;
		secret?: boolean;
		keyPlaceholder: string;
		testid: string;
	} = $props();

	function add() {
		rows = [...rows, secret ? { key: '', value: '', existing: false } : { key: '', value: '' }];
	}

	function remove(index: number) {
		rows = rows.filter((_, i) => i !== index);
	}
</script>

<fieldset class="flex flex-col gap-2" data-testid={testid}>
	<legend class="mb-1 text-sm font-medium">{label}</legend>
	{#each rows as row, index (index)}
		{@const stored = secret && 'existing' in row && row.existing}
		<div class="flex items-center gap-2">
			<Input
				class="w-2/5 font-mono"
				placeholder={keyPlaceholder}
				aria-label={t('mcp.form.rowName')}
				bind:value={row.key}
				disabled={stored}
			/>
			<Input
				class="flex-1 font-mono"
				type={secret ? 'password' : 'text'}
				autocomplete="off"
				aria-label={t('mcp.form.rowValue')}
				placeholder={stored
					? t('mcp.form.secretStored', { hint: ('hint' in row && row.hint) || '••••' })
					: ''}
				bind:value={row.value}
			/>
			<Button
				variant="ghost"
				size="icon"
				aria-label={t('mcp.form.removeRow')}
				onclick={() => remove(index)}
			>
				<X />
			</Button>
		</div>
	{/each}
	<Button variant="outline" size="sm" class="self-start" onclick={add}>
		<Plus />{t('mcp.form.addRow')}
	</Button>
</fieldset>
