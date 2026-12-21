<script lang="ts">
	import { onDestroy } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { LoaderCircle, Mic, MicOff } from '@lucide/svelte';
	import { ApiError } from '#lib/api/errors.ts';
	import { transcribe as transcribeAudio, type Transcription } from '#lib/api/speech.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import {
		RecorderFailure,
		recordingSupport,
		startRecording,
		type DictationState,
		type Recording,
		type RecordingSupport,
		type StartRecording
	} from '#lib/speech/recorder.ts';
	import { cn } from '#lib/utils.ts';

	// The microphone button of the composer (spec 28 §6.6): a click records, a second click stops and transcribes, Esc
	// while recording discards. The transcript goes to `oninsert`; nothing is sent.

	let {
		disabled = false,
		maxSeconds = 300,
		language = null,
		support = recordingSupport(),
		start = startRecording,
		transcribe = (wav: Blob) => transcribeAudio(wav, { language }),
		oninsert,
		onstate,
		onerror,
		class: className
	}: {
		disabled?: boolean;
		/** Recording stops by itself after this long (spec 28 §6.5). */
		maxSeconds?: number;
		/** Overrides the settings' language hint. */
		language?: string | null;
		support?: RecordingSupport;
		start?: StartRecording;
		transcribe?: (wav: Blob) => Promise<Transcription>;
		oninsert: (text: string) => void;
		onstate?: (state: DictationState) => void;
		/** After a failed transcription (the composer reloads the speech settings on readiness errors). */
		onerror?: (error: unknown) => void;
		class?: string;
	} = $props();

	let phase = $state<DictationState>('idle');
	let elapsed = $state(0);
	let level = $state(0);
	let announcement = $state('');
	let recording: Recording | null = null;
	let timer: ReturnType<typeof setInterval> | undefined;
	let startedAt = 0;

	const usable = $derived(support === 'ok');
	const label = $derived(
		phase === 'recording' ? t('speech.button.stop') : t('speech.button.start')
	);
	const title = $derived(
		support === 'insecure'
			? t('speech.button.insecure')
			: support === 'unsupported'
				? t('speech.button.unsupported')
				: label
	);
	const clock = $derived(`${Math.floor(elapsed / 60)}:${String(elapsed % 60).padStart(2, '0')}`);

	function setPhase(next: DictationState) {
		phase = next;
		onstate?.(next);
	}

	function stopTimer() {
		clearInterval(timer);
		timer = undefined;
		level = 0;
	}

	function onkeydown(event: KeyboardEvent) {
		if (event.key !== 'Escape' || phase !== 'recording') return;
		// Esc discards the recording; it must not also stop the run (the composer's Esc).
		event.preventDefault();
		event.stopPropagation();
		cancel();
	}

	function cancel() {
		recording?.cancel();
		recording = null;
		stopTimer();
		window.removeEventListener('keydown', onkeydown, true);
		setPhase('idle');
		announcement = t('speech.announce.discarded');
	}

	async function begin() {
		setPhase('starting');
		try {
			recording = await start();
		} catch (error) {
			setPhase('idle');
			const reason = error instanceof RecorderFailure ? error.reason : 'failed';
			toast.error(t(`speech.error.${reason}`));
			return;
		}
		startedAt = Date.now();
		elapsed = 0;
		window.addEventListener('keydown', onkeydown, true);
		timer = setInterval(() => {
			elapsed = Math.floor((Date.now() - startedAt) / 1000);
			level = recording?.level() ?? 0;
			if (elapsed >= maxSeconds) void finish();
		}, 100);
		setPhase('recording');
		announcement = t('speech.announce.recording');
	}

	async function finish() {
		const current = recording;
		if (!current || phase !== 'recording') return;
		recording = null;
		stopTimer();
		window.removeEventListener('keydown', onkeydown, true);
		setPhase('transcribing');
		announcement = t('speech.announce.transcribing');
		try {
			const wav = await current.stop();
			const result = await transcribe(wav);
			const text = result.text.trim();
			if (text) {
				oninsert(text);
				announcement = t('speech.announce.added');
			} else {
				toast.message(t('speech.empty'));
				announcement = t('speech.empty');
			}
		} catch (error) {
			onerror?.(error);
			if (error instanceof RecorderFailure) toast.error(t(`speech.error.${error.reason}`));
			else toast.error(error instanceof ApiError ? error.message : t('speech.error.failed'));
			announcement = '';
		} finally {
			setPhase('idle');
		}
	}

	function onclick() {
		if (phase === 'idle') void begin();
		else if (phase === 'recording') void finish();
	}

	onDestroy(() => {
		if (recording) cancel();
	});
</script>

<span class={cn('relative inline-flex items-center', className)}>
	{#if phase === 'recording'}
		<span
			class="mr-1 font-mono text-xs text-destructive tabular-nums"
			data-testid="dictation-clock"
			aria-hidden="true"
		>
			{clock}
		</span>
	{/if}
	<Button
		variant={phase === 'recording' ? 'destructive' : 'ghost'}
		size="icon"
		class={cn('relative rounded-full', phase !== 'recording' && 'text-muted-foreground')}
		aria-label={label}
		aria-pressed={phase === 'recording'}
		{title}
		disabled={disabled || !usable || phase === 'starting' || phase === 'transcribing'}
		data-testid="dictation-button"
		data-state={phase}
		{onclick}
	>
		{#if phase === 'recording'}
			<span
				class="pointer-events-none absolute inset-0 rounded-full ring-destructive/40 transition-[box-shadow] motion-reduce:transition-none"
				style:box-shadow="0 0 0 {Math.round(level * 6)}px var(--color-destructive, currentColor)"
				aria-hidden="true"
			></span>
			<Mic />
		{:else if phase === 'transcribing' || phase === 'starting'}
			<LoaderCircle class="animate-spin motion-reduce:animate-none" />
		{:else if !usable}
			<MicOff />
		{:else}
			<Mic />
		{/if}
	</Button>
	<span class="sr-only" role="status" aria-live="polite">{announcement}</span>
</span>
