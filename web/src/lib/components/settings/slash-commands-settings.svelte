<script lang="ts">
	import { Pencil, Plus, SquareSlash, Trash2 } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		builtinCommandNames,
		commandNamePattern,
		createSlashCommand,
		deleteSlashCommand,
		getSlashCommand,
		listSlashCommands,
		slashCommandEvent,
		slashCommandQueryKeys,
		updateSlashCommand,
		type SlashCommandDto
	} from '#lib/api/slash-commands.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// Settings → Slash commands (spec 20 §6.3, ST-06): the user's own `/` commands, each a prompt template with
	// {{input}}, {{date}} and {{agent.name}}, for every agent or one. Names follow [a-z0-9-]{1,32} and never take a
	// built-in's name (spec 19 §6.3); the server checks again.

	const queryClient = useQueryClient();
	const hub = useHub();
	const commands = createQuery(() => ({
		queryKey: slashCommandQueryKeys.list(),
		queryFn: () => listSlashCommands()
	}));
	const agents = createQuery(() => ({ queryKey: queryKeys.agents(), queryFn: () => listAgents() }));
	const agentNames = $derived(new Map((agents.data ?? []).map((a) => [a.id, a.name])));

	$effect(() => {
		const refetch = () =>
			void queryClient.invalidateQueries({ queryKey: slashCommandQueryKeys.all });
		const offs = [hub.on(slashCommandEvent, refetch), hub.onResynced(refetch)];
		return () => offs.forEach((off) => off());
	});

	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';

	let editorOpen = $state(false);
	let editing = $state<SlashCommandDto | null>(null);
	let name = $state('');
	let description = $state('');
	let promptTemplate = $state('');
	let agentId = $state('');
	let enabled = $state(true);
	let error = $state('');
	let busy = $state(false);
	let deleting = $state<SlashCommandDto | null>(null);

	const nameError = $derived.by(() => {
		const n = name.trim();
		if (!n) return '';
		if (!commandNamePattern.test(n)) return t('settings.commands.nameInvalid');
		if (builtinCommandNames.includes(n)) return t('settings.commands.nameBuiltin', { name: n });
		return '';
	});
	const editorTitle = $derived(
		editing ? t('settings.commands.editTitle', { name: editing.name }) : t('settings.commands.new')
	);
	const valid = $derived(!!name.trim() && !nameError && !!promptTemplate.trim());

	function open(command: SlashCommandDto | null) {
		editing = command;
		name = command?.name ?? '';
		description = command?.description ?? '';
		promptTemplate = command?.promptTemplate ?? '{{input}}';
		agentId = command?.agentId ?? '';
		enabled = command?.enabled ?? true;
		error = '';
		editorOpen = true;
	}

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : t('settings.saveFailed');
	}

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: slashCommandQueryKeys.all });
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (!valid) return;
		busy = true;
		error = '';
		const body = {
			name: name.trim(),
			description: description.trim() || null,
			promptTemplate,
			agentId: agentId || null,
			enabled
		};
		try {
			if (editing) {
				const current = await getSlashCommand(editing.id);
				await updateSlashCommand(editing.id, current.etag, body);
			} else {
				await createSlashCommand(body);
			}
			editorOpen = false;
			toast.success(t('settings.commands.saved', { name: body.name }));
			await refresh();
		} catch (e) {
			error = message(e);
		} finally {
			busy = false;
		}
	}

	async function toggle(command: SlashCommandDto) {
		try {
			const current = await getSlashCommand(command.id);
			await updateSlashCommand(command.id, current.etag, {
				name: command.name,
				description: command.description,
				promptTemplate: command.promptTemplate,
				agentId: command.agentId,
				enabled: !command.enabled
			});
			await refresh();
		} catch (e) {
			toast.error(message(e));
		}
	}

	async function remove() {
		const command = deleting;
		if (!command) return;
		busy = true;
		try {
			const current = await getSlashCommand(command.id);
			await deleteSlashCommand(command.id, current.etag);
			deleting = null;
			toast.success(t('settings.commands.deleted', { name: command.name }));
			await refresh();
		} catch (e) {
			toast.error(message(e));
		} finally {
			busy = false;
		}
	}
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="slash-commands-settings">
	<div class="flex flex-wrap items-start justify-between gap-3">
		<div class="flex min-w-0 flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.commands')}</h2>
			<p class="text-sm text-muted-foreground">{t('settings.commands.body')}</p>
		</div>
		<Button size="sm" onclick={() => open(null)} data-testid="command-new">
			<Plus />{t('settings.commands.new')}
		</Button>
	</div>

	{#if commands.isError}
		<p role="alert" class="text-sm text-destructive">{commands.error?.message}</p>
	{:else if commands.data && commands.data.length === 0}
		<EmptyState
			icon={SquareSlash}
			title={t('settings.commands.emptyTitle')}
			body={t('settings.commands.emptyBody')}
		/>
	{:else if commands.data}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each commands.data as command (command.id)}
				<li
					class="flex items-center gap-2 px-3 py-2"
					data-testid="command-row"
					data-name={command.name}
				>
					<div class="flex min-w-0 flex-1 flex-col gap-0.5">
						<span class="flex flex-wrap items-center gap-x-2 gap-y-0.5">
							<span class="font-mono text-sm font-medium break-all">/{command.name}</span>
							<Badge class="max-w-full truncate">
								{command.agentId
									? (agentNames.get(command.agentId) ?? t('settings.commands.unknownAgent'))
									: t('settings.commands.allAgents')}
							</Badge>
						</span>
						{#if command.description}
							<span class="truncate text-xs text-muted-foreground">{command.description}</span>
						{/if}
					</div>
					<label class="flex shrink-0 items-center gap-2 text-xs text-muted-foreground">
						<input
							type="checkbox"
							checked={command.enabled}
							onchange={() => toggle(command)}
							data-testid="command-enabled"
						/>
						<span class="sr-only sm:not-sr-only">{t('settings.commands.enabled')}</span>
					</label>
					<Button
						variant="ghost"
						size="icon"
						aria-label={t('settings.commands.editOf', { name: command.name })}
						title={t('settings.commands.edit')}
						onclick={() => open(command)}
						data-testid="command-edit"
					>
						<Pencil />
					</Button>
					<Button
						variant="ghost"
						size="icon"
						aria-label={t('settings.commands.deleteOf', { name: command.name })}
						title={t('settings.commands.delete')}
						onclick={() => (deleting = command)}
						data-testid="command-delete"
					>
						<Trash2 />
					</Button>
				</li>
			{/each}
		</ul>
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</Card>

<Dialog bind:open={editorOpen} title={editorTitle} class="max-h-[85vh] overflow-y-auto p-5">
	<h2 class="mb-4 text-base font-semibold">{editorTitle}</h2>
	<form class="flex flex-col gap-4" onsubmit={save} data-testid="command-editor">
		<div class="flex flex-col gap-1.5">
			<Label for="command-name">{t('settings.commands.name')}</Label>
			<div class="flex items-center gap-1">
				<span class="font-mono text-sm text-muted-foreground">/</span>
				<Input
					id="command-name"
					bind:value={name}
					maxlength={32}
					autocomplete="off"
					aria-invalid={!!nameError}
					class="font-mono"
				/>
			</div>
			{#if nameError}<p class="text-xs text-destructive">{nameError}</p>{/if}
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="command-description">{t('settings.commands.description')}</Label>
			<Input id="command-description" bind:value={description} maxlength={500} />
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="command-scope">{t('settings.commands.scope')}</Label>
			<select id="command-scope" class={select} bind:value={agentId}>
				<option value="">{t('settings.commands.allAgents')}</option>
				{#each agents.data ?? [] as agent (agent.id)}
					<option value={agent.id}>{agent.name}</option>
				{/each}
			</select>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="command-template">{t('settings.commands.template')}</Label>
			<textarea
				id="command-template"
				rows="6"
				maxlength={8000}
				class="rounded-md border border-input bg-surface px-3 py-2 font-mono text-sm shadow-xs"
				bind:value={promptTemplate}></textarea>
			<p class="text-xs text-muted-foreground">{t('settings.commands.templateHelp')}</p>
		</div>
		<label class="flex items-center gap-2 text-sm">
			<input type="checkbox" bind:checked={enabled} />{t('settings.commands.enabled')}
		</label>
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (editorOpen = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={!valid || busy} data-testid="command-save">
				{t('settings.commands.save')}
			</Button>
		</div>
	</form>
</Dialog>

<Dialog
	bind:open={() => deleting !== null, (v) => !v && (deleting = null)}
	title={t('settings.commands.deleteTitle', { name: deleting?.name ?? '' })}
	description={t('settings.commands.deleteBody')}
	class="p-5"
>
	<h2 class="text-base font-semibold">
		{t('settings.commands.deleteTitle', { name: deleting?.name ?? '' })}
	</h2>
	<p class="mt-1 mb-4 text-sm text-muted-foreground">{t('settings.commands.deleteBody')}</p>
	<div class="flex justify-end gap-2">
		<Button variant="outline" onclick={() => (deleting = null)}>{t('common.cancel')}</Button>
		<Button
			variant="destructive"
			disabled={busy}
			onclick={remove}
			data-testid="command-delete-confirm"
		>
			{t('settings.commands.delete')}
		</Button>
	</div>
</Dialog>
