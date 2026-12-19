<script lang="ts">
	import { useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { FileUp } from '@lucide/svelte';
	import {
		galleryQueryKeys,
		importPack,
		packQueryKeys,
		type PackImportPreview,
		type PackOrigin
	} from '#lib/api/home-packs.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';
	import PackImportPreviewView from './pack-import-preview.svelte';

	// Importing a pack (spec 26 §6.9): a zip or a URL is always previewed first (a dry run); Install sends it again.
	// Setting `request` (the packs list's "Update") previews that origin the same way.

	let {
		request = $bindable(null),
		sources = true,
		oninstalled
	}: {
		request?: PackOrigin | null;
		/** Whether to offer a file and a URL; the Gallery tab only previews what its entries send. */
		sources?: boolean;
		oninstalled?: () => void;
	} = $props();

	const queryClient = useQueryClient();
	let url = $state('');
	let input = $state<HTMLInputElement | null>(null);
	let origin = $state<PackOrigin | null>(null);
	let result = $state<PackImportPreview | null>(null);
	let busy = $state(false);

	async function preview(next: PackOrigin) {
		origin = next;
		result = null;
		busy = true;
		try {
			result = await importPack(next, { dryRun: true });
		} catch (error) {
			origin = null;
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			busy = false;
		}
	}

	$effect(() => {
		if (!request) return;
		const next = request;
		request = null;
		void preview(next);
	});

	function chooseFile(event: Event & { currentTarget: HTMLInputElement }) {
		const file = event.currentTarget.files?.[0];
		event.currentTarget.value = '';
		if (file) void preview({ file });
	}

	function previewUrl(event: SubmitEvent) {
		event.preventDefault();
		if (url.trim()) void preview({ url: url.trim() });
	}

	async function install(downgrade: boolean) {
		if (!origin || !result) return;
		busy = true;
		try {
			// The same bytes as previewed: a URL import checks the hash of the zip that was shown.
			const target: PackOrigin = 'url' in origin ? { ...origin, sha256: result.sha256 } : origin;
			const pack = await importPack(target, { dryRun: false, downgrade });
			toast.success(
				t('settings.home.share.installed', { title: pack.title, version: pack.version })
			);
			await queryClient.invalidateQueries({ queryKey: packQueryKeys.all });
			await queryClient.invalidateQueries({ queryKey: galleryQueryKeys.all });
			await queryClient.invalidateQueries({ queryKey: ['home', 'design'] });
			cancel();
			url = '';
			oninstalled?.();
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			busy = false;
		}
	}

	function cancel() {
		origin = null;
		result = null;
	}
</script>

<div class="flex flex-col gap-3" data-testid="home-pack-import">
	{#if sources}
		<div class="flex flex-col gap-1">
			<h3 class="text-sm font-medium">{t('settings.home.share.import')}</h3>
			<p class="text-xs text-muted-foreground">{t('settings.home.share.importBody')}</p>
		</div>
		<div class="flex flex-wrap items-end gap-2">
			<input
				bind:this={input}
				type="file"
				accept=".zip,application/zip"
				class="hidden"
				onchange={chooseFile}
				data-testid="home-pack-file"
			/>
			<Button variant="outline" size="sm" disabled={busy} onclick={() => input?.click()}>
				<FileUp />{t('settings.home.share.chooseFile')}
			</Button>
			<form class="flex flex-1 flex-wrap items-end gap-2" onsubmit={previewUrl}>
				<div class="flex min-w-60 flex-1 flex-col gap-1.5">
					<Label for="home-pack-url">{t('settings.home.share.url')}</Label>
					<Input
						id="home-pack-url"
						type="url"
						bind:value={url}
						placeholder={t('settings.home.share.urlPlaceholder')}
					/>
				</div>
				<Button
					type="submit"
					size="sm"
					disabled={busy || !url.trim()}
					data-testid="home-pack-url-check"
				>
					{t('settings.home.share.check')}
				</Button>
			</form>
		</div>
	{/if}
	{#if busy && !result}
		<p class="text-sm text-muted-foreground" role="status">{t('settings.home.share.checking')}</p>
	{/if}
	{#if result}
		<PackImportPreviewView preview={result} {busy} oninstall={install} oncancel={cancel} />
	{/if}
</div>
