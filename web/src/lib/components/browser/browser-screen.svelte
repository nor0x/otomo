<script lang="ts">
	import { Keyboard } from '@lucide/svelte';
	import { onMount } from 'svelte';
	import { screenUrl } from '#lib/api/browser.ts';
	import { retryDelay } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import {
		jpegFrame,
		keyInput,
		mouseButton,
		screenPoint,
		textInput,
		type ScreenInput
	} from './screen-input.ts';

	// The streamed screen of a headful browser (spec 10 §5.3, §7): JPEG frames drawn on a canvas scaled to fit,
	// and — only while this user drives — mouse, wheel, keys and text sent back. The server drops input from anyone
	// else anyway (D17). Touch works as the mouse; the keyboard button opens the phone keyboard.

	let {
		sandboxId,
		driving,
		class: className
	}: { sandboxId: string; driving: boolean; class?: string } = $props();

	type State = 'connecting' | 'connected' | 'reconnecting';

	let status = $state<State>('connecting');
	let hasFrame = $state(false);
	let canvas = $state<HTMLCanvasElement | null>(null);
	let keys = $state<HTMLTextAreaElement | null>(null);

	let socket: WebSocket | null = null;
	let attempt = 0;
	let timer: ReturnType<typeof setTimeout> | undefined;
	let disposed = false;
	let decoding = false;
	let pending: Blob | null = null;
	let lastMove = 0;

	function send(input: ScreenInput) {
		if (!driving || socket?.readyState !== WebSocket.OPEN) return;
		socket.send(JSON.stringify(input));
	}

	async function draw(jpeg: Blob) {
		if (decoding) {
			// Keep only the newest frame while one decodes.
			pending = jpeg;
			return;
		}
		decoding = true;
		try {
			let next: Blob | null = jpeg;
			while (next && !disposed) {
				pending = null;
				const bitmap = await createImageBitmap(next);
				if (canvas) {
					if (canvas.width !== bitmap.width) canvas.width = bitmap.width;
					if (canvas.height !== bitmap.height) canvas.height = bitmap.height;
					canvas.getContext('2d')?.drawImage(bitmap, 0, 0);
					hasFrame = true;
				}
				bitmap.close();
				next = pending;
			}
		} catch {
			// A broken frame: wait for the next one.
		} finally {
			decoding = false;
		}
	}

	function connect() {
		if (disposed) return;
		status = attempt === 0 ? 'connecting' : 'reconnecting';
		const ws = new WebSocket(screenUrl(sandboxId));
		ws.binaryType = 'arraybuffer';
		socket = ws;
		ws.onopen = () => {
			attempt = 0;
			status = 'connected';
		};
		ws.onmessage = (event: MessageEvent<ArrayBuffer | string>) => {
			if (typeof event.data === 'string') return;
			const bytes = new Uint8Array(event.data);
			if (bytes[0] !== jpegFrame) return;
			void draw(new Blob([bytes.subarray(1)], { type: 'image/jpeg' }));
		};
		ws.onclose = () => {
			if (socket !== ws) return;
			socket = null;
			if (disposed) return;
			status = 'reconnecting';
			timer = setTimeout(connect, Math.max(1000, retryDelay(attempt++)));
		};
	}

	function point(event: MouseEvent) {
		if (!canvas || !hasFrame) return null;
		return screenPoint(
			event.clientX,
			event.clientY,
			canvas.getBoundingClientRect(),
			canvas.width,
			canvas.height
		);
	}

	function pointer(event: PointerEvent, action: 'down' | 'up' | 'move') {
		if (!driving) return;
		const at = point(event);
		if (!at) return;
		if (action === 'move') {
			// About 30 moves a second is plenty; presses always go.
			const now = performance.now();
			if (now - lastMove < 33) return;
			lastMove = now;
			send({ type: 'mouse', ...at, action });
			return;
		}
		event.preventDefault();
		const button = event.pointerType === 'mouse' ? mouseButton(event.button) : 0;
		if (button === null) return;
		if (action === 'down') {
			canvas?.setPointerCapture(event.pointerId);
			// Keys typed next go to the sandbox.
			keys?.focus({ preventScroll: true });
		}
		send({ type: 'mouse', ...at, button, action });
	}

	function wheel(event: WheelEvent) {
		if (!driving) return;
		const at = point(event);
		if (!at) return;
		event.preventDefault();
		const deltaY = event.deltaMode === 1 ? event.deltaY * 40 : event.deltaY;
		if (deltaY) send({ type: 'mouse', ...at, action: 'wheel', deltaY });
	}

	function key(event: KeyboardEvent, action: 'down' | 'up') {
		if (!driving) return;
		const input = keyInput(event, action);
		if (!input) return;
		event.preventDefault();
		send(input);
	}

	function typed(event: Event) {
		const input = event as InputEvent;
		for (const message of textInput(input.inputType, input.data)) send(message);
		if (keys) keys.value = '';
	}

	function openKeyboard() {
		keys?.focus();
	}

	onMount(() => {
		connect();
		return () => {
			disposed = true;
			clearTimeout(timer);
			socket?.close();
		};
	});
</script>

<div
	class={cn('relative flex min-h-0 flex-col overflow-hidden rounded-md bg-black', className)}
	data-testid="browser-screen"
	data-status={status}
	data-frame={hasFrame ? 'shown' : 'none'}
>
	<canvas
		bind:this={canvas}
		class={cn(
			'h-full min-h-0 w-full flex-1 object-contain',
			driving ? 'cursor-default touch-none' : 'cursor-not-allowed'
		)}
		aria-label={t('browser.screen.label')}
		onpointerdown={(e) => pointer(e, 'down')}
		onpointerup={(e) => pointer(e, 'up')}
		onpointermove={(e) => pointer(e, 'move')}
		onwheel={wheel}
		oncontextmenu={(e) => driving && e.preventDefault()}
	></canvas>
	<!-- The keyboard's focus target: desktop keys arrive as key events, a phone keyboard's text as input events. -->
	<textarea
		bind:this={keys}
		class="pointer-events-none absolute bottom-0 left-0 size-px opacity-0"
		aria-label={t('browser.screen.keys')}
		autocapitalize="off"
		autocomplete="off"
		spellcheck="false"
		tabindex={driving ? 0 : -1}
		onkeydown={(e) => key(e, 'down')}
		onkeyup={(e) => key(e, 'up')}
		oninput={typed}></textarea>
	{#if status !== 'connected' || !hasFrame}
		<div
			class="absolute inset-0 flex items-center justify-center text-sm text-white/70"
			role="status"
		>
			{t(status === 'connected' ? 'browser.screen.waiting' : `browser.screen.${status}`)}
		</div>
	{/if}
	{#if driving}
		<button
			type="button"
			class="absolute right-2 bottom-2 hidden rounded-md bg-white/15 p-2 text-white [@media(pointer:coarse)]:block"
			aria-label={t('browser.screen.keyboard')}
			title={t('browser.screen.keyboard')}
			onclick={openKeyboard}
		>
			<Keyboard class="size-4" />
		</button>
	{/if}
</div>
