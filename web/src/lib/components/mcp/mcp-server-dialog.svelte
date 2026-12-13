<script lang="ts">
	import {
		createMcpServer,
		emptyMcpForm,
		mcpFormFromServer,
		mcpFormProblems,
		mcpRequestFromForm,
		updateMcpServer,
		type McpAuth,
		type McpForm,
		type McpServer,
		type McpTransport,
		type ToolApprovalOverride
	} from '#lib/api/mcp.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import KeyValueRows from './key-value-rows.svelte';

	// Add or edit an MCP server (spec 13 §7): transport tabs, write-only secrets, auth type, default approval.

	let {
		open = $bindable(false),
		server = null,
		etag = '',
		onsaved
	}: {
		open?: boolean;
		/** Null adds a new server. */
		server?: McpServer | null;
		etag?: string;
		onsaved: (server: McpServer) => void;
	} = $props();

	const transports: McpTransport[] = ['Http', 'Stdio'];
	const auths: McpAuth[] = ['None', 'Bearer', 'OAuth'];
	const approvals: ToolApprovalOverride[] = ['Inherit', 'AlwaysAsk', 'NeverAsk'];
	const argsPlaceholder = ['-y', '@modelcontextprotocol/server-filesystem'].join('\n');

	let form = $state<McpForm>(emptyMcpForm());
	let touched = $state(false);
	let saving = $state(false);
	let error = $state('');

	$effect(() => {
		if (open) {
			form = server ? mcpFormFromServer(server) : emptyMcpForm();
			touched = false;
			error = '';
		}
	});

	const problems = $derived(mcpFormProblems(form));
	const problem = (field: keyof typeof problems) =>
		touched && problems[field] ? t(problems[field] as MessageKey) : '';

	async function save(event: SubmitEvent) {
		event.preventDefault();
		touched = true;
		if (Object.keys(problems).length > 0) return;
		saving = true;
		error = '';
		try {
			const body = mcpRequestFromForm(form);
			const result = server
				? await updateMcpServer(server.id, etag, body)
				: await createMcpServer(body);
			open = false;
			onsaved(result.server);
		} catch (e) {
			error =
				e instanceof ApiError
					? e.status === 412
						? t('mcp.form.conflict')
						: (e.detail ?? e.title)
					: String(e);
		} finally {
			saving = false;
		}
	}
</script>

<Dialog
	bind:open
	title={server ? t('mcp.form.editTitle') : t('mcp.form.addTitle')}
	class="max-h-[85vh] max-w-2xl overflow-y-auto"
>
	<form class="flex flex-col gap-4 p-5" data-testid="mcp-server-dialog" onsubmit={save} novalidate>
		<h2 class="text-base font-semibold">
			{server ? t('mcp.form.editTitle') : t('mcp.form.addTitle')}
		</h2>

		<div class="flex flex-col gap-1.5">
			<Label for="mcp-name">{t('mcp.form.name')}</Label>
			<Input
				id="mcp-name"
				class="font-mono"
				bind:value={form.name}
				aria-invalid={!!problem('name')}
				placeholder="github"
			/>
			<p class="text-xs text-muted-foreground">{t('mcp.form.nameHelp')}</p>
			{#if problem('name')}<p class="text-xs text-destructive">{problem('name')}</p>{/if}
		</div>

		<div
			role="tablist"
			aria-label={t('mcp.form.transport')}
			class="flex gap-1 rounded-md bg-muted p-1"
		>
			{#each transports as transport (transport)}
				<button
					type="button"
					role="tab"
					aria-selected={form.transport === transport}
					class={cn(
						'flex-1 rounded px-3 py-1.5 text-sm transition-colors',
						form.transport === transport
							? 'bg-surface font-medium shadow-xs'
							: 'hover:bg-surface/60'
					)}
					onclick={() => (form.transport = transport)}
				>
					{t(`mcp.transport.${transport}`)}
				</button>
			{/each}
		</div>

		{#if form.transport === 'Stdio'}
			<p class="text-xs text-muted-foreground">{t('mcp.form.stdioHelp')}</p>
			<div class="flex flex-col gap-1.5">
				<Label for="mcp-command">{t('mcp.form.command')}</Label>
				<Input
					id="mcp-command"
					class="font-mono"
					bind:value={form.command}
					placeholder="npx"
					aria-invalid={!!problem('command')}
				/>
				{#if problem('command')}<p class="text-xs text-destructive">{problem('command')}</p>{/if}
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="mcp-args">{t('mcp.form.args')}</Label>
				<textarea
					id="mcp-args"
					rows="3"
					class="rounded-md border border-input bg-surface px-3 py-2 font-mono text-sm shadow-xs"
					bind:value={form.args}
					placeholder={argsPlaceholder}></textarea>
				<p class="text-xs text-muted-foreground">{t('mcp.form.argsHelp')}</p>
			</div>
			<KeyValueRows
				bind:rows={form.env}
				label={t('mcp.form.env')}
				keyPlaceholder="NAME"
				testid="mcp-env"
			/>
			<KeyValueRows
				bind:rows={form.secretEnv}
				label={t('mcp.form.secretEnv')}
				keyPlaceholder="API_KEY"
				secret
				testid="mcp-secret-env"
			/>
		{:else}
			<div class="flex flex-col gap-1.5">
				<Label for="mcp-url">{t('mcp.form.url')}</Label>
				<Input
					id="mcp-url"
					class="font-mono"
					bind:value={form.url}
					placeholder="https://mcp.example.com/mcp"
					aria-invalid={!!problem('url')}
				/>
				{#if problem('url')}<p class="text-xs text-destructive">{problem('url')}</p>{/if}
			</div>
			<KeyValueRows
				bind:rows={form.headers}
				label={t('mcp.form.headers')}
				keyPlaceholder="X-Team"
				testid="mcp-headers"
			/>
			<KeyValueRows
				bind:rows={form.secretHeaders}
				label={t('mcp.form.secretHeaders')}
				keyPlaceholder="X-Api-Key"
				secret
				testid="mcp-secret-headers"
			/>
			<div class="flex flex-col gap-1.5">
				<Label for="mcp-auth">{t('mcp.form.auth')}</Label>
				<select
					id="mcp-auth"
					class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
					bind:value={form.auth}
				>
					{#each auths as auth (auth)}
						<option value={auth}>{t(`mcp.auth.${auth}`)}</option>
					{/each}
				</select>
				{#if form.auth === 'OAuth'}
					<p class="text-xs text-muted-foreground">{t('mcp.form.oauthHelp')}</p>
				{/if}
			</div>
			{#if form.auth === 'Bearer'}
				<div class="flex flex-col gap-1.5">
					<Label for="mcp-token">{t('mcp.form.token')}</Label>
					<Input
						id="mcp-token"
						type="password"
						autocomplete="off"
						class="font-mono"
						bind:value={form.bearerToken}
						placeholder={form.hasBearerToken ? t('mcp.form.tokenStored') : ''}
						aria-invalid={!!problem('bearerToken')}
					/>
					{#if problem('bearerToken')}
						<p class="text-xs text-destructive">{problem('bearerToken')}</p>
					{/if}
				</div>
			{/if}
		{/if}

		<div class="flex flex-col gap-1.5">
			<Label for="mcp-approval">{t('mcp.form.defaultApproval')}</Label>
			<select
				id="mcp-approval"
				class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
				bind:value={form.defaultApproval}
			>
				{#each approvals as value (value)}
					<option {value}>{t(`agents.approvals.override.${value}`)}</option>
				{/each}
			</select>
			<p class="text-xs text-muted-foreground">{t('mcp.form.defaultApprovalHelp')}</p>
		</div>

		<label class="flex items-center gap-2 text-sm">
			<input type="checkbox" class="accent-primary" bind:checked={form.enabled} />
			{t('mcp.form.enabled')}
		</label>

		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (open = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={saving}>{t('mcp.form.save')}</Button>
		</div>
	</form>
</Dialog>
