<script lang="ts">
	import { RotateCcw } from '@lucide/svelte';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { browserQueryKeys, resetBrowserProfile } from '#lib/api/browser.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';

	// "Reset browser profile" (spec 10 §6.2): after a confirmation, the browser stops and its profile folder in the
	// sandbox is deleted, so the agent's next browser step starts logged out of every site.

	let { sandboxId }: { sandboxId: string } = $props();

	const queryClient = useQueryClient();
	let open = $state(false);
	let busy = $state(false);

	async function reset() {
		busy = true;
		try {
			await resetBrowserProfile(sandboxId);
			toast.success(t('browser.reset.done'));
			open = false;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
			void queryClient.invalidateQueries({ queryKey: browserQueryKeys.state(sandboxId) });
		}
	}
</script>

<Button size="sm" variant="outline" onclick={() => (open = true)}>
	<RotateCcw />{t('browser.reset.action')}
</Button>

<Dialog bind:open title={t('browser.reset.title')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('browser.reset.title')}</h2>
		<p class="text-sm">{t('browser.reset.body')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (open = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" disabled={busy} onclick={reset}>
				{t('browser.reset.confirm')}
			</Button>
		</div>
	</div>
</Dialog>
