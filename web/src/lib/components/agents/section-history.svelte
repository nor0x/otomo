<script lang="ts">
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { GitCompare, RotateCcw } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import {
		diffLines,
		getVersion,
		listVersions,
		queryKeys,
		restoreVersion,
		type Agent,
		type AgentVersionSummary
	} from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	let {
		agent,
		dirty,
		onrestored
	}: {
		agent: Agent;
		/** Restoring replaces the draft; the editor asks before discarding unsaved changes. */
		dirty: boolean;
		onrestored: (result: { agent: Agent; etag: string }) => void;
	} = $props();

	const versions = createQuery(() => ({
		queryKey: [...queryKeys.versions(agent.id), agent.currentVersion.number],
		queryFn: () => listVersions(agent.id)
	}));

	let compareWith = $state<number | null>(null);
	const compared = createQuery(() => ({
		queryKey: queryKeys.version(agent.id, compareWith ?? 0),
		queryFn: () => getVersion(agent.id, compareWith ?? 0),
		enabled: compareWith !== null
	}));
	const rows = $derived(
		compared.data
			? diffLines(
					JSON.stringify(compared.data.config, null, 2),
					JSON.stringify(agent.currentVersion.config, null, 2)
				)
			: []
	);

	let restoring = $state<AgentVersionSummary | null>(null);
	let restoreOpen = $state(false);
	let busy = $state(false);

	async function restore() {
		if (!restoring) return;
		const number = restoring.number;
		busy = true;
		try {
			const result = await restoreVersion(agent.id, number);
			restoreOpen = false;
			compareWith = null;
			toast.success(t('agents.history.restored', { number }));
			onrestored(result);
		} catch (e) {
			toast.error(e instanceof Error ? e.message : String(e));
		} finally {
			busy = false;
		}
	}

	const rowColors = {
		same: '',
		removed: 'bg-destructive/10',
		added: 'bg-status-ok/10',
		changed: 'bg-status-waiting/10'
	};
</script>

<div class="flex flex-col gap-4">
	<h3 class="text-sm font-medium">{t('agents.history.versions')}</h3>
	{#if versions.isError}
		<p role="alert" class="text-sm text-destructive">{versions.error?.message}</p>
	{/if}
	<ul class="divide-y rounded-md border" data-testid="version-list">
		{#each versions.data ?? [] as version (version.id)}
			<li class="flex flex-wrap items-center gap-3 p-3" data-version={version.number}>
				<span class="font-medium tabular-nums">
					{t('agents.editor.version', { number: version.number })}
				</span>
				{#if version.isCurrent}
					<span class="rounded-full bg-primary/10 px-2 py-0.5 text-xs text-primary">
						{t('agents.history.current')}
					</span>
				{/if}
				<span class="min-w-0 flex-1 truncate text-sm text-muted-foreground">
					{version.changeNote || t('agents.history.noNote')}
				</span>
				<time class="text-xs text-muted-foreground" datetime={version.createdAt}>
					{formatDateTime(version.createdAt)}
				</time>
				{#if !version.isCurrent}
					<div class="flex gap-1">
						<Button
							variant="ghost"
							size="sm"
							aria-pressed={compareWith === version.number}
							onclick={() => (compareWith = compareWith === version.number ? null : version.number)}
						>
							<GitCompare />{t('agents.history.compare')}
						</Button>
						<Button
							variant="outline"
							size="sm"
							onclick={() => {
								restoring = version;
								restoreOpen = true;
							}}
						>
							<RotateCcw />{t('agents.history.restore')}
						</Button>
					</div>
				{/if}
			</li>
		{/each}
	</ul>

	{#if compareWith !== null && compared.data}
		<section class="flex flex-col gap-2" data-testid="version-diff">
			<h4 class="text-sm font-medium">
				{t('agents.history.diffTitle', { left: compareWith, right: agent.currentVersion.number })}
			</h4>
			{#if rows.every((row) => row.kind === 'same')}
				<p class="text-sm text-muted-foreground">{t('agents.history.noChanges')}</p>
			{:else}
				<div class="max-h-[32rem] overflow-auto rounded-md border font-mono text-xs">
					<table class="w-full border-collapse">
						<tbody>
							{#each rows as row, index (index)}
								<tr class={cn(rowColors[row.kind])} data-kind={row.kind}>
									<td class="w-1/2 border-r px-2 py-0.5 align-top whitespace-pre-wrap">
										{row.left ?? ''}
									</td>
									<td class="w-1/2 px-2 py-0.5 align-top whitespace-pre-wrap">{row.right ?? ''}</td>
								</tr>
							{/each}
						</tbody>
					</table>
				</div>
			{/if}
		</section>
	{/if}
</div>

<Dialog
	bind:open={restoreOpen}
	title={t('agents.history.restoreTitle', { number: restoring?.number ?? 0 })}
>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">
			{t('agents.history.restoreTitle', { number: restoring?.number ?? 0 })}
		</h2>
		<p class="text-sm">{t('agents.history.restoreBody', { number: restoring?.number ?? 0 })}</p>
		{#if dirty}<p class="text-sm text-status-waiting">{t('agents.editor.discardBody')}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (restoreOpen = false)}>{t('common.cancel')}</Button>
			<Button disabled={busy} onclick={restore}>{t('agents.history.restore')}</Button>
		</div>
	</div>
</Dialog>
