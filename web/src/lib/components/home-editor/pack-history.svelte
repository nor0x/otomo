<script lang="ts">
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { listAgents } from '#lib/api/agents.ts';
	import {
		getPackVersions,
		packQueryKeys,
		restorePackVersion,
		type PackVersion
	} from '#lib/api/home-packs.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';

	// A pack's history (spec 26 §6.4): its kept versions with change notes and who made them (agents with their
	// avatar); "Preview" shows a design at that version without activating it, "Restore" saves that version's files as
	// a new version (local pack only).

	let {
		packId,
		current,
		design,
		readOnly = false,
		dirty = false,
		onrestored
	}: {
		packId: string;
		current: number;
		/** The design reference to preview at a version, if any. */
		design?: string;
		readOnly?: boolean;
		/** The draft has unsaved changes: restoring waits until they are saved or discarded. */
		dirty?: boolean;
		onrestored?: (version: number) => void;
	} = $props();

	const queryClient = useQueryClient();
	const versions = createQuery(() => ({
		queryKey: [...packQueryKeys.versions(packId), current],
		queryFn: () => getPackVersions(packId)
	}));
	const agents = createQuery(() => ({
		queryKey: ['agents', 'list', 'home-history'],
		queryFn: () => listAgents(),
		staleTime: 60_000
	}));
	const agentOf = (id: string | null) =>
		id ? (agents.data ?? []).find((agent) => agent.id === id) : undefined;

	let restoring = $state<number | null>(null);
	async function restore(version: PackVersion) {
		restoring = version.number;
		try {
			const result = await restorePackVersion(packId, version.number);
			toast.success(t('homeEditor.history.restored', { number: version.number }));
			await queryClient.invalidateQueries({ queryKey: packQueryKeys.all });
			await queryClient.invalidateQueries({ queryKey: ['home', 'design'] });
			onrestored?.(result.version);
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			restoring = null;
		}
	}

	const previewHref = (number: number) =>
		design ? `/?preview=${encodeURIComponent(design)}&version=${number}` : null;
</script>

<section
	class="flex flex-col gap-2 p-4"
	data-testid="home-history"
	aria-labelledby="home-history-title"
>
	<h3 id="home-history-title" class="text-sm font-semibold">{t('homeEditor.history.title')}</h3>
	{#if versions.isPending}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else if versions.isError}
		<p class="text-sm text-destructive" role="alert">{versions.error.message}</p>
	{:else}
		<ol class="flex flex-col divide-y rounded-md border">
			{#each versions.data as version (version.number)}
				{@const agent = agentOf(version.createdByAgentId)}
				<li
					class="flex flex-wrap items-center gap-3 px-3 py-2 text-sm"
					data-testid="home-history-version"
					data-number={version.number}
				>
					<span class="w-10 font-mono text-xs text-muted-foreground">v{version.number}</span>
					<span class="flex min-w-0 flex-1 flex-col">
						<span class="truncate">{version.changeNote ?? t('homeEditor.history.noNote')}</span>
						<span class="flex items-center gap-1.5 text-xs text-muted-foreground">
							{#if agent}
								<AgentAvatar
									seed={agent.appearance?.avatarSeed}
									agentId={agent.id}
									size={16}
									mode="static"
								/>
								{agent.name} ·
							{:else if version.createdByAgentId}
								{t('homeEditor.history.agent')} ·
							{/if}
							{formatDateTime(version.createdAt)}
						</span>
					</span>
					{#if version.number === current}
						<span class="text-xs text-muted-foreground">{t('homeEditor.history.current')}</span>
					{:else}
						{@const href = previewHref(version.number)}
						{#if href}
							<Button size="sm" variant="ghost" {href}>{t('homeEditor.history.preview')}</Button>
						{/if}
						{#if !readOnly}
							<Button
								size="sm"
								variant="outline"
								disabled={restoring !== null || dirty}
								title={dirty ? t('homeEditor.history.dirty') : undefined}
								onclick={() => restore(version)}
								data-testid="home-history-restore"
							>
								{t('homeEditor.history.restore')}
							</Button>
						{/if}
					{/if}
				</li>
			{/each}
		</ol>
	{/if}
</section>
