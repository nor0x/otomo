<script lang="ts">
	import { KeyRound } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		forgetSessionSecret,
		sessionSecretQueryKeys,
		type SessionSecret
	} from '#lib/api/session-secrets.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';

	/** The thread's session secrets with their expiry and hosts, and "Forget" (spec 30 §7). Never a value. */
	let {
		open = $bindable(false),
		threadId,
		secrets
	}: {
		open?: boolean;
		threadId: string;
		secrets: SessionSecret[];
	} = $props();

	const queryClient = useQueryClient();
	let busy = $state<string | null>(null);

	async function forget(secret: SessionSecret) {
		busy = `${secret.agentId}/${secret.name}`;
		try {
			await forgetSessionSecret(threadId, secret.agentId, secret.name);
			toast.success(t('chat.secrets.forgotten', { name: secret.name }));
		} catch (error) {
			if (!(error instanceof ApiError && error.status === 404)) {
				toast.error(error instanceof ApiError ? error.title : String(error));
			}
		} finally {
			busy = null;
			await queryClient.invalidateQueries({ queryKey: sessionSecretQueryKeys.thread(threadId) });
		}
	}
</script>

<Dialog bind:open title={t('chat.secrets.title')}>
	<div class="flex flex-col gap-4 p-5" data-testid="session-secrets">
		<h2 class="flex items-center gap-2 text-base font-semibold">
			<KeyRound class="size-4" />{t('chat.secrets.title')}
		</h2>
		{#if secrets.length}
			<ul class="flex flex-col divide-y rounded-md border">
				{#each secrets as secret (`${secret.agentId}/${secret.name}`)}
					<li class="flex items-center gap-3 px-3 py-2" data-testid="session-secret">
						<div class="flex min-w-0 flex-1 flex-col">
							<code class="truncate font-mono text-sm">{secret.name}</code>
							<span class="text-xs text-muted-foreground">
								{t('chat.secrets.expires', { time: formatDateTime(secret.expiresAt) })}
							</span>
							<span class="truncate text-xs text-muted-foreground">
								{secret.allowedHosts.length
									? t('chat.secrets.hosts', { hosts: secret.allowedHosts.join(', ') })
									: t('chat.secrets.sandboxOnly')}
							</span>
						</div>
						<Button
							variant="outline"
							size="sm"
							disabled={busy !== null}
							onclick={() => void forget(secret)}
							data-testid="session-secret-forget"
						>
							{t('chat.secrets.forget')}
						</Button>
					</li>
				{/each}
			</ul>
		{:else}
			<p class="text-sm text-muted-foreground">{t('chat.secrets.empty')}</p>
		{/if}
		<p class="text-xs text-muted-foreground">{t('chat.secrets.note')}</p>
		<div class="flex justify-end">
			<Button variant="ghost" onclick={() => (open = false)}>{t('common.close')}</Button>
		</div>
	</div>
</Dialog>
