<script lang="ts">
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';
	import ConfirmPasswordForm from './confirm-password-form.svelte';

	// Fresh authentication (D35): asks for the password before a sensitive action (a backup download) and calls
	// `onconfirmed` once the server accepted it; the action is then allowed for 10 minutes.

	let {
		open = $bindable(false),
		reason,
		onconfirmed
	}: { open?: boolean; reason: string; onconfirmed: () => void | Promise<void> } = $props();
</script>

<Dialog bind:open title={t('reauth.title')} description={reason} class="p-5">
	{#if open}
		<ConfirmPasswordForm
			{reason}
			oncancel={() => (open = false)}
			onconfirmed={async () => {
				open = false;
				await onconfirmed();
			}}
		/>
	{/if}
</Dialog>
