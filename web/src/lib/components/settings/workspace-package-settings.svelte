<script lang="ts">
	import { Download, KeyRound, Upload } from '@lucide/svelte';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		exportWorkspace,
		importWorkspace,
		type WorkspaceImportAction,
		type WorkspaceImportResult
	} from '#lib/api/workspace-package.ts';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';

	// Configuration export and import (spec 20 §6.5): pick a package, see a dry run, then import. Secret values never
	// travel; the secrets the package names that do not exist here are listed.

	const queryClient = useQueryClient();

	let exporting = $state(false);
	let open = $state(false);
	let file = $state<File | null>(null);
	let overwrite = $state(false);
	let result = $state<WorkspaceImportResult | null>(null);
	let busy = $state(false);
	let error = $state('');

	$effect(() => {
		if (!open) {
			file = null;
			overwrite = false;
			result = null;
			error = '';
		}
	});

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : String(e);
	}

	async function exportNow() {
		exporting = true;
		try {
			await exportWorkspace();
		} catch (e) {
			toast.error(message(e));
		} finally {
			exporting = false;
		}
	}

	async function run(dryRun: boolean) {
		if (!file) return;
		busy = true;
		error = '';
		try {
			result = await importWorkspace(file, { dryRun, overwrite });
			if (!dryRun) {
				await queryClient.invalidateQueries();
				toast.success(t('workspacePackage.imported'));
			}
		} catch (e) {
			result = null;
			error = message(e);
		} finally {
			busy = false;
		}
	}

	async function pick(event: Event & { currentTarget: HTMLInputElement }) {
		file = event.currentTarget.files?.[0] ?? null;
		result = null;
		await run(true);
	}

	async function toggleOverwrite() {
		if (result?.dryRun) await run(true);
	}

	const kinds: Record<string, MessageKey> = {
		agent: 'workspacePackage.kind.agent',
		skill: 'workspacePackage.kind.skill',
		outputType: 'workspacePackage.kind.outputType',
		sandboxTemplate: 'workspacePackage.kind.sandboxTemplate',
		mcpServer: 'workspacePackage.kind.mcpServer',
		job: 'workspacePackage.kind.job',
		slashCommand: 'workspacePackage.kind.slashCommand',
		preference: 'workspacePackage.kind.preference',
		homePack: 'workspacePackage.kind.homePack'
	};

	function kindLabel(kind: string): string {
		const key = kinds[kind];
		return key ? t(key) : kind;
	}

	const actions: Record<WorkspaceImportAction, [MessageKey, MessageKey]> = {
		Create: ['workspacePackage.action.create', 'workspacePackage.action.createPlanned'],
		Update: ['workspacePackage.action.update', 'workspacePackage.action.updatePlanned'],
		Skip: ['workspacePackage.action.skip', 'workspacePackage.action.skipPlanned'],
		Error: ['workspacePackage.action.error', 'workspacePackage.action.errorPlanned']
	};

	function actionLabel(action: WorkspaceImportAction, dryRun: boolean): string {
		return t(actions[action][dryRun ? 1 : 0]);
	}

	const badgeClasses: Record<WorkspaceImportAction, string> = {
		Create: '',
		Update: 'bg-muted text-foreground',
		Skip: 'border bg-transparent text-muted-foreground',
		Error: 'bg-destructive text-destructive-foreground'
	};

	let counts = $derived.by(() => {
		const c: Record<WorkspaceImportAction, number> = { Create: 0, Update: 0, Skip: 0, Error: 0 };
		for (const item of result?.items ?? []) c[item.action]++;
		return c;
	});
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="workspace-package">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('workspacePackage.title')}</h2>
		<p class="text-sm text-muted-foreground">{t('workspacePackage.body')}</p>
	</div>
	<div class="flex flex-wrap gap-2">
		<Button
			size="sm"
			variant="outline"
			onclick={exportNow}
			disabled={exporting}
			data-testid="workspace-export"
		>
			<Download />{t('workspacePackage.export')}
		</Button>
		<Button
			size="sm"
			variant="outline"
			onclick={() => (open = true)}
			data-testid="workspace-import"
		>
			<Upload />{t('workspacePackage.import')}
		</Button>
	</div>
</Card>

<Dialog
	bind:open
	title={t('workspacePackage.importTitle')}
	class="max-h-[85vh] max-w-2xl overflow-y-auto p-5"
>
	<div class="flex flex-col gap-4" data-testid="workspace-import-dialog">
		<h2 class="text-base font-semibold">{t('workspacePackage.importTitle')}</h2>
		<p class="text-sm text-muted-foreground">{t('workspacePackage.importHelp')}</p>
		<label class="flex flex-col gap-1.5 text-sm font-medium">
			{t('workspacePackage.file')}
			<input
				type="file"
				accept=".zip,application/zip"
				class="text-sm"
				onchange={pick}
				disabled={busy}
				data-testid="workspace-import-file"
			/>
		</label>
		{#if file}
			<label class="flex items-start gap-2 text-sm">
				<input
					type="checkbox"
					class="mt-1 accent-primary"
					bind:checked={overwrite}
					onchange={toggleOverwrite}
					disabled={busy || (result !== null && !result.dryRun)}
					data-testid="workspace-import-overwrite"
				/>
				<span>{t('workspacePackage.overwrite')}</span>
			</label>
		{/if}
		{#if busy}<p class="text-sm text-muted-foreground">{t('common.loading')}</p>{/if}
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}

		{#if result}
			<p class="text-sm font-medium" data-testid="workspace-import-summary">
				{t(result.dryRun ? 'workspacePackage.summaryPlanned' : 'workspacePackage.summaryDone', {
					create: String(counts.Create),
					update: String(counts.Update),
					skip: String(counts.Skip),
					error: String(counts.Error)
				})}
			</p>

			{#if result.missingSecrets.length > 0}
				<div
					class="flex flex-col gap-2 rounded-md bg-amber-500/10 p-3 text-sm text-amber-800 dark:text-amber-200"
					data-testid="workspace-import-missing"
				>
					<p class="flex items-start gap-2">
						<KeyRound class="mt-0.5 size-4 shrink-0" />{t('workspacePackage.missingSecrets')}
					</p>
					<ul class="flex flex-col gap-1 pl-6">
						{#each result.missingSecrets as secret (secret.name)}
							<li data-testid="workspace-missing-secret" data-name={secret.name}>
								<span class="font-medium">{secret.name}</span>
								<span class="text-xs">
									— {secret.usedBy.map((u) => `${kindLabel(u.kind)} ${u.name}`).join(', ')}
								</span>
							</li>
						{/each}
					</ul>
					<a href="/settings/secrets" class="pl-6 underline">{t('workspacePackage.openSecrets')}</a>
				</div>
			{/if}

			<ul class="flex flex-col divide-y rounded-md border text-sm">
				{#each result.items as item, i (i)}
					<li
						class="flex flex-col gap-1 px-3 py-2"
						data-testid="workspace-import-item"
						data-kind={item.kind}
						data-name={item.name}
						data-action={item.action}
					>
						<div class="flex flex-wrap items-center gap-2">
							<Badge class={badgeClasses[item.action]}>
								{actionLabel(item.action, result.dryRun)}
							</Badge>
							<span class="text-muted-foreground">{kindLabel(item.kind)}</span>
							<span class="min-w-0 truncate font-medium">{item.name}</span>
						</div>
						{#each item.messages as m, j (j)}
							<p class="text-xs text-muted-foreground">{m}</p>
						{/each}
					</li>
				{/each}
			</ul>
		{/if}

		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (open = false)}>
				{result && !result.dryRun ? t('common.close') : t('common.cancel')}
			</Button>
			{#if result?.dryRun}
				<Button
					onclick={() => run(false)}
					disabled={busy || counts.Create + counts.Update === 0}
					data-testid="workspace-import-submit"
				>
					{t('workspacePackage.importSubmit')}
				</Button>
			{/if}
		</div>
	</div>
</Dialog>
