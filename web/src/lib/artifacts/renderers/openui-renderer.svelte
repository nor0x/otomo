<script lang="ts">
	import { onMount } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { goto } from '$app/navigation';
	import { artifactFileUrl, fetchArtifactResource, type ArtifactFile } from '#lib/api/artifacts.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { saveBlob } from '#lib/api/sandboxes.ts';
	import { createQuery } from '@tanstack/svelte-query';
	import { submitToThread, threadApi, threadKeys } from '#lib/api/threads.ts';
	import ExternalLinkDialog from '#lib/components/home-surface/external-link-dialog.svelte';
	import { setComposeDraft } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import { newRequestId } from '#lib/utils.ts';
	import type { OpenUiAction } from '#lib/openui/actions.ts';
	import { ChatActionRunner, type ChatUiHost, type UiSource } from '#lib/openui/chat-actions.ts';
	import { loadOpenUiBlock, openUiBlock } from '#lib/openui/embed.ts';
	import FileText from './file-text.svelte';

	// An `openui` artifact (spec 27 §6.6): `index.oui` of the shown version, with the `file` and `home.*` query tools.
	// In the panel, the artifact page and the gallery (`artifact`), `@ToAssistant` sends to the artifact's thread and
	// opens it; in the home widget and block (`widget`, the rule of §6.3 and D70) it only prefills that composer.

	let {
		artifactId,
		agentId,
		threadId = null,
		version,
		file,
		surface = 'artifact'
	}: {
		artifactId: string;
		agentId: string;
		threadId?: string | null;
		version: number;
		file: ArtifactFile;
		surface?: 'artifact' | 'widget';
	} = $props();

	let externalUrl = $state<string | null>(null);
	let ready = $state(!!openUiBlock());
	const Block = $derived(ready ? openUiBlock() : null);
	onMount(() => {
		if (!ready) void loadOpenUiBlock().then(() => (ready = true));
	});

	// In the panel and on the artifact page, a UI sends to the artifact's thread: not when it has none or it is archived.
	const thread = createQuery(() => ({
		queryKey: threadKeys.detail(threadId ?? ''),
		queryFn: () => threadApi.getThread(threadId!),
		enabled: surface === 'artifact' && !!threadId
	}));
	const sendBlocked = $derived(
		surface !== 'artifact'
			? null
			: !threadId || thread.isError
				? t('openui.artifact.noThread')
				: thread.data?.archived
					? t('openui.artifact.archived')
					: null
	);

	const threadPath = () => (threadId ? `/agents/${agentId}/threads/${threadId}` : null);

	function compose(text: string) {
		setComposeDraft(agentId, text, threadId);
		void goto(threadPath() ?? `/agents/${agentId}/threads/new`);
	}

	const host: ChatUiHost = {
		agentId: () => agentId,
		async send(text, uiAction) {
			if (surface === 'widget') {
				compose(text);
				return true;
			}
			const path = threadPath();
			if (!threadId || !path || sendBlocked) return false;
			try {
				await submitToThread(threadId, {
					requestId: newRequestId(),
					text,
					attachments: [],
					mode: 'Queue',
					uiAction
				});
				await goto(path);
				return true;
			} catch (error) {
				toast.error(error instanceof ApiError ? error.title : t('chat.composer.sendFailed'));
				return false;
			}
		},
		compose,
		openUrl: (url) => (externalUrl = url),
		copy: (text) =>
			toast(t('openui.copyTitle'), {
				description: text.length > 120 ? `${text.slice(0, 120)}…` : text,
				action: {
					label: t('home.intent.copy'),
					onClick: () => void navigator.clipboard.writeText(text)
				}
			}),
		goto: (path) => void goto(path),
		refuse: (reason) => console.warn(`[openui] action refused: ${reason}`),
		download: (path) => void download(path)
	};

	async function download(path: string) {
		try {
			const response = await fetchArtifactResource(
				`${artifactFileUrl(artifactId, version, path)}?download=true`
			);
			saveBlob(await response.blob(), path.split('/').pop() ?? path);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		}
	}
	const runner = new ChatActionRunner(host);
	const source = $derived<UiSource>({ kind: 'Artifact', artifactId, versionNumber: version });
</script>

<div data-testid="artifact-openui">
	<FileText {artifactId} {version} {file}>
		{#snippet children(text: string)}
			{#if Block}
				<Block
					source={text}
					{surface}
					artifact={{ artifactId, version }}
					stateKey={`artifact.${artifactId}.${version}`}
					{sendBlocked}
					onaction={(action: OpenUiAction) => void runner.runFrom(source, action)}
				/>
			{:else}
				<p class="text-sm text-muted-foreground">{t('openui.loading')}</p>
			{/if}
		{/snippet}
	</FileText>
</div>
<ExternalLinkDialog bind:url={externalUrl} />
