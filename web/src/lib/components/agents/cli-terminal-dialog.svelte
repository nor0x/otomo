<script lang="ts">
	import { Info } from '@lucide/svelte';
	import type { TerminalLaunch } from '#lib/api/external-cli.ts';
	import Terminal from '#lib/components/sandbox/terminal.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';

	// A sandbox terminal for an external CLI (spec 08 §6.1 step 3, §6.6): the server chose the command (the CLI's
	// sign-in or the resume of a vendor session); the terminal session runs it when it opens.

	let {
		open = $bindable(false),
		launch,
		title,
		notice,
		onclose
	}: {
		open?: boolean;
		launch: TerminalLaunch | null;
		title: string;
		notice?: string;
		/** Called once the dialog closes (or the command in it ended). */
		onclose?: () => void;
	} = $props();

	let exited = $state(false);

	$effect(() => {
		if (!open) return;
		exited = false;
		return () => onclose?.();
	});
</script>

<Dialog bind:open {title} class="top-[5vh] max-w-3xl">
	<div class="flex max-h-[90vh] flex-col gap-3 p-4" data-testid="cli-terminal">
		<h2 class="text-base font-semibold">{title}</h2>
		{#if notice}
			<p
				class="flex items-start gap-2 text-xs text-muted-foreground"
				data-testid="cli-terminal-notice"
			>
				<Info class="mt-0.5 size-3.5 shrink-0" />{notice}
			</p>
		{/if}
		{#if launch}
			<p class="truncate font-mono text-xs text-muted-foreground" title={launch.command}>
				$ {launch.command}
			</p>
			<Terminal
				sandboxId={launch.sandboxId}
				session={launch.session}
				class="h-80 min-h-0 sm:h-96"
				onexit={() => (exited = true)}
			/>
		{/if}
		<div class="flex items-center justify-end gap-2">
			{#if exited}
				<span class="flex-1 text-xs text-muted-foreground">
					{t('agents.harness.terminalEnded')}
				</span>
			{/if}
			<Button variant={exited ? 'default' : 'outline'} onclick={() => (open = false)}>
				{t('common.close')}
			</Button>
		</div>
	</div>
</Dialog>
