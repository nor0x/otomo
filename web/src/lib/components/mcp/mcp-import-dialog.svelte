<script lang="ts">
	import { importMcpServers, type McpImportResult } from '#lib/api/mcp.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Import servers from a client config (`mcpServers` / `servers` / a bare map, spec 13 §5.3). Values that look like
	// credentials become secrets on the server; the warnings say what was left out.

	let {
		open = $bindable(false),
		onimported
	}: { open?: boolean; onimported: (result: McpImportResult) => void } = $props();

	let json = $state('');
	let busy = $state(false);
	let error = $state('');
	let result = $state<McpImportResult | null>(null);

	$effect(() => {
		if (open) {
			json = '';
			error = '';
			result = null;
		}
	});

	async function submit() {
		busy = true;
		error = '';
		try {
			result = await importMcpServers(json);
			onimported(result);
			if (result.warnings.length === 0) open = false;
		} catch (e) {
			error = e instanceof ApiError ? (e.detail ?? e.title) : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('mcp.import.title')} class="max-h-[85vh] max-w-2xl overflow-y-auto">
	<div class="flex flex-col gap-4 p-5" data-testid="mcp-import-dialog">
		<h2 class="text-base font-semibold">{t('mcp.import.title')}</h2>
		<p class="text-sm text-muted-foreground">{t('mcp.import.help')}</p>
		{#if result}
			<p class="text-sm">{t('mcp.import.created', { count: result.created.length })}</p>
			{#if result.warnings.length}
				<ul class="flex list-disc flex-col gap-1 pl-5 text-sm text-amber-800 dark:text-amber-200">
					{#each result.warnings as warning, i (i)}<li>{warning}</li>{/each}
				</ul>
			{/if}
			<div class="flex justify-end">
				<Button onclick={() => (open = false)}>{t('common.close')}</Button>
			</div>
		{:else}
			<div class="flex flex-col gap-1.5">
				<Label for="mcp-import-json">{t('mcp.import.json')}</Label>
				<textarea
					id="mcp-import-json"
					rows="12"
					spellcheck="false"
					class="rounded-md border border-input bg-surface px-3 py-2 font-mono text-xs shadow-xs"
					bind:value={json}
					placeholder={'{\n  "mcpServers": {\n    "files": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-filesystem"] }\n  }\n}'}
				></textarea>
			</div>
			{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
			<div class="flex justify-end gap-2">
				<Button variant="outline" onclick={() => (open = false)}>{t('common.cancel')}</Button>
				<Button disabled={busy || !json.trim()} onclick={submit}>{t('mcp.import.submit')}</Button>
			</div>
		{/if}
	</div>
</Dialog>
