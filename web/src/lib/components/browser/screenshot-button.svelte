<script lang="ts">
	import { Camera, ChevronDown, LoaderCircle } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import {
		saveBrowserScreenshot,
		screenshotSandboxPath,
		type SavedScreenshot
	} from '#lib/api/browser.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import ScreenshotToast from './screenshot-toast.svelte';

	// "Screenshot" in the browser view (spec 10 §7, BR-08): saves the visible area (or, from the menu, the whole page)
	// of the active tab into the sandbox's `workspace/screenshots/`, then offers to open it, copy its path or put the
	// path into the message box. Nothing reaches the agent unless the user sends it.

	let {
		sandboxId,
		disabled = false,
		save = saveBrowserScreenshot,
		onopen,
		oncompose,
		onsaved,
		class: className
	}: {
		sandboxId: string;
		disabled?: boolean;
		/** Saves the screenshot; replaced in tests. */
		save?: (sandboxId: string, fullPage: boolean) => Promise<SavedScreenshot>;
		/** "Open in Files" with the screenshot's absolute sandbox path. */
		onopen: (path: string) => void;
		/** "Add to message" with the screenshot's absolute sandbox path. */
		oncompose: (path: string) => void;
		onsaved?: (saved: SavedScreenshot) => void;
		class?: string;
	} = $props();

	let status = $state<'idle' | 'saving' | 'error'>('idle');
	let error = $state('');

	async function take(fullPage: boolean) {
		if (status === 'saving') return;
		status = 'saving';
		error = '';
		try {
			const saved = await save(sandboxId, fullPage);
			status = 'idle';
			onsaved?.(saved);
			const path = screenshotSandboxPath(saved);
			toast.custom(ScreenshotToast, {
				duration: 10_000,
				componentProps: {
					path: saved.path,
					onopen: () => onopen(path),
					oncopy: () => void copy(path),
					oncompose: () => oncompose(path)
				}
			});
		} catch (caught) {
			status = 'error';
			error = caught instanceof ApiError ? caught.title : String(caught);
			toast.error(t('browser.screenshot.failed', { error }));
		}
	}

	async function copy(path: string) {
		try {
			await navigator.clipboard.writeText(path);
			toast.success(t('browser.screenshot.copied'));
		} catch (caught) {
			toast.error(String(caught));
		}
	}

	const label = $derived(
		status === 'saving' ? t('browser.screenshot.saving') : t('browser.screenshot.save')
	);
</script>

<div
	class={cn('inline-flex items-center', className)}
	data-testid="screenshot-button"
	data-state={status}
>
	<Button
		size="icon"
		variant="ghost"
		aria-label={label}
		title={status === 'error' ? t('browser.screenshot.failed', { error }) : label}
		aria-busy={status === 'saving'}
		disabled={disabled || status === 'saving'}
		onclick={() => take(false)}
		data-testid="screenshot-save"
	>
		{#if status === 'saving'}
			<LoaderCircle class="animate-spin" />
		{:else}
			<Camera class={cn(status === 'error' && 'text-destructive')} />
		{/if}
	</Button>
	<Menu
		items={[
			{ label: t('browser.screenshot.visible'), onselect: () => void take(false) },
			{ label: t('browser.screenshot.fullPage'), onselect: () => void take(true) }
		]}
	>
		{#snippet trigger({ props })}
			<Button
				{...props}
				size="icon"
				variant="ghost"
				class="w-5"
				aria-label={t('browser.screenshot.options')}
				title={t('browser.screenshot.options')}
				disabled={disabled || status === 'saving'}
			>
				<ChevronDown class="size-3" />
			</Button>
		{/snippet}
	</Menu>
</div>
