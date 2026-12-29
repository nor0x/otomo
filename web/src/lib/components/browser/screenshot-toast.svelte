<script lang="ts">
	import { Camera } from '@lucide/svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The toast after "Screenshot" saved the browser's page into the sandbox (spec 10 §7, BR-08): where it went, and
	// what to do with it. Shown through `toast.custom`, which gives `closeToast`.

	let {
		path,
		onopen,
		oncopy,
		oncompose,
		closeToast
	}: {
		/** The path relative to the workspace, as shown. */
		path: string;
		onopen: () => void;
		oncopy: () => void;
		oncompose: () => void;
		closeToast?: () => void;
	} = $props();

	function run(action: () => void) {
		action();
		closeToast?.();
	}
</script>

<div
	class="flex w-(--width,356px) max-w-full flex-col gap-2 rounded-lg border bg-surface p-3 text-sm text-foreground shadow-lg"
	data-testid="screenshot-toast"
>
	<p class="flex items-center gap-2 font-medium">
		<Camera class="size-4 shrink-0 text-primary" />{t('browser.screenshot.saved')}
	</p>
	<p class="text-xs break-all text-muted-foreground" data-testid="screenshot-toast-path">
		{t('browser.screenshot.savedTo', { path })}
	</p>
	<div class="flex flex-wrap gap-1">
		<Button size="sm" variant="outline" onclick={() => run(onopen)}>
			{t('browser.screenshot.openInFiles')}
		</Button>
		<Button size="sm" variant="ghost" onclick={() => run(oncopy)}>
			{t('browser.screenshot.copyPath')}
		</Button>
		<Button size="sm" variant="ghost" onclick={() => run(oncompose)}>
			{t('browser.screenshot.addToMessage')}
		</Button>
	</div>
</div>
