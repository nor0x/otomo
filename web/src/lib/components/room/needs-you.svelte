<script lang="ts">
	import { Check, X } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		answerInputRequest,
		type ApprovalPayload,
		type InputRequest,
		type QuestionPayload
	} from '#lib/api/inputs.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { approvalGuard } from '#lib/home/guard.ts';
	import { t } from '#lib/i18n/t.ts';

	// What a "Needs you" agent waits for (spec 23 §7.2): its oldest request in one line, a single approval answered
	// in place (the spec 15 card in compact form), several as "3 waiting" opening the inbox, or its error.

	let {
		agentId,
		agentName,
		requests,
		errorCode
	}: {
		agentId: string;
		agentName: string;
		requests: InputRequest[];
		errorCode: string | null;
	} = $props();

	const oldest = $derived(requests[0]);
	const payload = $derived(oldest?.payload as ApprovalPayload | QuestionPayload | undefined);
	const line = $derived.by(() => {
		if (!payload) return errorCode ? t('room.failed', { code: errorCode }) : t('room.waitingOne');
		if (payload.kind === 'Approval')
			return payload.summary || t('room.wantsToRun', { tool: payload.toolName });
		return payload.prompt;
	});
	const openHref = $derived(
		oldest ? `/agents/${agentId}/threads/${oldest.threadId}` : `/agents/${agentId}`
	);
	let busy = $state(false);

	// In a themed or templated home, the unthemed dialog answers (spec 26 §6.6).
	const guard = approvalGuard();

	async function answer(decision: 'approve' | 'reject') {
		if (!oldest) return;
		if (guard.guarded) {
			guard.open(oldest, agentName);
			return;
		}
		busy = true;
		try {
			await answerInputRequest(
				oldest.id,
				decision === 'approve' ? { decision, remember: 'once' } : { decision }
			);
		} catch (error) {
			if (error instanceof ApiError && error.errorCode === 'not_pending')
				toast.info(t('input.error.notPending'));
			else
				toast.error(
					error instanceof ApiError ? (error.detail ?? error.title) : t('input.error.failed')
				);
		} finally {
			busy = false;
		}
	}
</script>

<div class="flex min-w-0 flex-1 flex-wrap items-center gap-x-3 gap-y-2">
	<p class="min-w-0 flex-1 text-sm" data-testid="room-need">
		<span class="font-medium">{agentName}</span>
		<span class="text-muted-foreground"> · </span>
		{#if requests.length > 1}
			<a
				href="/inbox?agent={agentId}"
				class="underline-offset-2 hover:underline"
				data-testid="room-waiting"
			>
				{t('room.waiting', { count: requests.length })}
			</a>
		{:else}
			<span class="break-words">{line}</span>
		{/if}
	</p>
	<div class="flex items-center gap-1.5">
		{#if requests.length === 1 && payload?.kind === 'Approval'}
			<Button
				size="sm"
				disabled={busy}
				onclick={() => void answer('approve')}
				aria-label={t('room.approveOf', { name: agentName })}
				data-testid="room-approve"
			>
				<Check />{t('input.approval.approve')}
			</Button>
			<Button
				size="sm"
				variant="outline"
				disabled={busy}
				onclick={() => void answer('reject')}
				aria-label={t('room.denyOf', { name: agentName })}
				data-testid="room-deny"
			>
				<X />{t('room.deny')}
			</Button>
		{/if}
		<Button
			size="sm"
			variant="ghost"
			href={openHref}
			aria-label={t('room.openOf', { name: agentName })}
			data-testid="room-open"
		>
			{t('room.open')}
		</Button>
	</div>
</div>
