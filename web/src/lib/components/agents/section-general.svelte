<script lang="ts">
	import { Archive, ArchiveRestore, Copy, Download, Trash2 } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import FormField from '#lib/components/common/form-field.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AvatarPickerDialog from '#lib/avatars/avatar-picker-dialog.svelte';
	import { effectiveSeed } from '#lib/avatars/seeds.ts';
	import {
		archiveAgent,
		deleteAgent,
		duplicateAgent,
		exportAgent,
		setEnabled,
		unarchiveAgent,
		type Agent,
		type AgentAppearance
	} from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	let {
		agent,
		name = $bindable(),
		slug = $bindable(),
		description = $bindable(),
		appearance = $bindable(),
		fieldErrors = {},
		onleave
	}: {
		agent: Agent;
		name: string;
		slug: string;
		description: string;
		appearance: AgentAppearance;
		fieldErrors?: Record<string, string[]>;
		/** Called before navigating away after delete or duplicate, so the unsaved-changes guard lets it pass. */
		onleave: () => void;
	} = $props();

	const queryClient = useQueryClient();
	let duplicateOpen = $state(false);
	let duplicateName = $state('');
	let deleteOpen = $state(false);
	let lookOpen = $state(false);
	let busy = $state(false);

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: ['agent', agent.id] });
		await queryClient.invalidateQueries({ queryKey: ['agents'] });
	}

	async function run(action: () => Promise<unknown>, message?: string) {
		busy = true;
		try {
			await action();
			if (message) toast.success(message);
		} catch (e) {
			toast.error(e instanceof Error ? e.message : String(e));
		} finally {
			busy = false;
		}
	}

	const toggleEnabled = (enabled: boolean) =>
		run(async () => {
			await setEnabled(agent.id, enabled);
			await refresh();
		});

	const archive = () =>
		run(
			async () => {
				if (agent.archivedAt) await unarchiveAgent(agent.id);
				else await archiveAgent(agent.id);
				await refresh();
			},
			agent.archivedAt ? t('agents.general.unarchived') : t('agents.general.archived')
		);

	const download = () =>
		run(async () => {
			const { blob, fileName } = await exportAgent(agent.id);
			const url = URL.createObjectURL(blob);
			const link = document.createElement('a');
			link.href = url;
			link.download = fileName;
			link.click();
			setTimeout(() => URL.revokeObjectURL(url), 10_000);
		});

	async function duplicate(event: SubmitEvent) {
		event.preventDefault();
		await run(async () => {
			const { agent: copy } = await duplicateAgent(agent.id, duplicateName.trim());
			duplicateOpen = false;
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			onleave();
			await goto(`/agents/${copy.id}/settings`);
		}, t('agents.general.duplicated'));
	}

	const remove = () =>
		run(async () => {
			await deleteAgent(agent.id);
			deleteOpen = false;
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			onleave();
			await goto('/agents');
		}, t('agents.general.deleted'));
</script>

<div class="flex flex-col gap-5">
	<div class="grid gap-4 sm:grid-cols-2">
		<FormField
			id="agent-name"
			label={t('agents.general.name')}
			bind:value={name}
			required
			maxlength={100}
			errors={fieldErrors.name}
		/>
		<FormField
			id="agent-slug"
			label={t('agents.general.slug')}
			bind:value={slug}
			required
			maxlength={64}
			hint={t('agents.general.slugHint')}
			errors={fieldErrors.slug}
		/>
	</div>
	<FormField
		id="agent-description"
		label={t('agents.general.description')}
		bind:value={description}
		maxlength={500}
		errors={fieldErrors.description}
	/>
	<div class="flex flex-col gap-1.5">
		<span class="text-sm font-medium">{t('agents.general.look')}</span>
		<div class="flex items-center gap-3" data-testid="agent-look">
			<AgentAvatar seed={appearance.avatarSeed} agentId={agent.id} size={56} />
			<Button
				variant="outline"
				size="sm"
				onclick={() => (lookOpen = true)}
				data-testid="change-look"
			>
				{t('agents.general.changeLook')}
			</Button>
		</div>
		<AvatarPickerDialog
			bind:open={lookOpen}
			seed={effectiveSeed(appearance.avatarSeed, agent.id)}
			agentId={agent.id}
			onsave={(look: Pick<AgentAppearance, 'avatarSeed' | 'color'>) =>
				(appearance = { ...appearance, ...look })}
		/>
		{#if fieldErrors.appearance}
			<p class="text-xs text-destructive">{fieldErrors.appearance.join(' ')}</p>
		{/if}
	</div>

	<label class="flex items-start gap-3 rounded-md border p-3">
		<input
			type="checkbox"
			class="mt-0.5 accent-primary"
			checked={agent.enabled}
			disabled={busy}
			data-testid="agent-enabled"
			onchange={(e) => toggleEnabled(e.currentTarget.checked)}
		/>
		<span class="flex flex-col gap-0.5">
			<span class="text-sm font-medium">{t('agents.general.enabled')}</span>
			<span class="text-xs text-muted-foreground">{t('agents.general.enabledHint')}</span>
		</span>
	</label>

	<div class="flex flex-col gap-2">
		<h3 class="text-sm font-medium">{t('agents.general.actions')}</h3>
		<div class="flex flex-wrap gap-2">
			<Button
				variant="outline"
				size="sm"
				disabled={busy}
				onclick={() => {
					duplicateName = t('agents.general.duplicateName', { name: agent.name });
					duplicateOpen = true;
				}}
			>
				<Copy />{t('agents.general.duplicate')}
			</Button>
			<Button variant="outline" size="sm" disabled={busy} onclick={download}>
				<Download />{t('agents.general.export')}
			</Button>
			<Button variant="outline" size="sm" disabled={busy} onclick={archive}>
				{#if agent.archivedAt}<ArchiveRestore />{t('agents.general.unarchive')}{:else}<Archive />{t(
						'agents.general.archive'
					)}{/if}
			</Button>
			<Button
				variant="destructive"
				size="sm"
				disabled={busy || !agent.archivedAt}
				title={agent.archivedAt ? undefined : t('agents.general.deleteHint')}
				onclick={() => (deleteOpen = true)}
			>
				<Trash2 />{t('agents.general.delete')}
			</Button>
		</div>
		{#if !agent.archivedAt}
			<p class="text-xs text-muted-foreground">{t('agents.general.deleteHint')}</p>
		{/if}
	</div>
</div>

<Dialog bind:open={duplicateOpen} title={t('agents.general.duplicate')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={duplicate}>
		<h2 class="text-base font-semibold">{t('agents.general.duplicate')}</h2>
		<FormField
			id="duplicate-name"
			label={t('agents.general.name')}
			bind:value={duplicateName}
			required
			maxlength={100}
		/>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (duplicateOpen = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={busy || !duplicateName.trim()}>
				{t('agents.general.duplicate')}
			</Button>
		</div>
	</form>
</Dialog>

<Dialog bind:open={deleteOpen} title={t('agents.general.deleteTitle', { name: agent.name })}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('agents.general.deleteTitle', { name: agent.name })}</h2>
		<p class="text-sm">{t('agents.general.deleteBody')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" disabled={busy} onclick={remove}>
				{t('agents.general.delete')}
			</Button>
		</div>
	</div>
</Dialog>
