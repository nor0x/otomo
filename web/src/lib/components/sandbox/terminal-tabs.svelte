<script lang="ts">
	import { onMount } from 'svelte';
	import { Plus, X } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { closeTerminal, listTerminals, nextSessionName } from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import Terminal from './terminal.svelte';

	// Session tabs (spec 09 §7): `main` plus any the user opens. Only the active one is attached; the others keep
	// running in tmux and reattach when chosen.

	let { sandboxId, class: className }: { sandboxId: string; class?: string } = $props();

	let sessions = $state<string[]>(['main']);
	let active = $state('main');

	onMount(() => {
		listTerminals(sandboxId).then(
			(existing) => {
				const names = existing.map((s) => s.session).filter((n) => !sessions.includes(n));
				sessions = [...sessions, ...names];
			},
			() => {}
		);
	});

	function add() {
		const name = nextSessionName(sessions);
		sessions = [...sessions, name];
		active = name;
	}

	async function close(name: string) {
		try {
			await closeTerminal(sandboxId, name);
		} catch (error) {
			if (!(error instanceof ApiError && error.status === 404))
				toast.error(error instanceof ApiError ? error.title : String(error));
		}
		const index = sessions.indexOf(name);
		sessions = sessions.filter((s) => s !== name);
		if (!sessions.length) sessions = ['main'];
		if (active === name) active = sessions[Math.max(0, index - 1)] ?? 'main';
	}
</script>

<div class={cn('flex min-h-0 flex-col gap-1', className)}>
	<div
		class="flex items-center gap-1 overflow-x-auto"
		role="tablist"
		aria-label={t('sandbox.terminal.sessions')}
	>
		{#each sessions as name (name)}
			<div
				class={cn(
					'flex items-center rounded-md border text-xs',
					active === name ? 'bg-accent text-accent-foreground' : 'hover:bg-muted'
				)}
			>
				<button
					type="button"
					role="tab"
					aria-selected={active === name}
					class="px-2 py-1 font-mono"
					onclick={() => (active = name)}
				>
					{name}
				</button>
				<button
					type="button"
					class="rounded p-1 text-muted-foreground hover:text-foreground"
					aria-label={t('sandbox.terminal.close', { name })}
					onclick={() => void close(name)}
				>
					<X class="size-3" />
				</button>
			</div>
		{/each}
		<button
			type="button"
			class="rounded-md p-1 text-muted-foreground hover:bg-muted"
			aria-label={t('sandbox.terminal.new')}
			title={t('sandbox.terminal.new')}
			onclick={add}
		>
			<Plus class="size-4" />
		</button>
	</div>
	{#key active}
		<Terminal {sandboxId} session={active} class="min-h-64 flex-1" />
	{/key}
</div>
