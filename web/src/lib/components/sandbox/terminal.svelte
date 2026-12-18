<script lang="ts">
	import { onMount } from 'svelte';
	import type { Terminal } from '@xterm/xterm';
	import type { FitAddon } from '@xterm/addon-fit';
	import '@xterm/xterm/css/xterm.css';
	import { terminalUrl } from '#lib/api/sandboxes.ts';
	import { retryDelay } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { controlKey, extraKeys, type ExtraKey } from './terminal-keys.ts';

	// One tmux session of the agent's sandbox (spec 09 §5.3, §7): binary frames are terminal bytes both ways, text
	// frames are JSON control. The session lives in the sandbox, so a dropped connection reattaches and sandboxd
	// replays the scrollback.

	let {
		sandboxId,
		session = 'main',
		class: className,
		onexit
	}: {
		sandboxId: string;
		session?: string;
		class?: string;
		onexit?: (code: number) => void;
	} = $props();

	type State = 'connecting' | 'connected' | 'reconnecting' | 'exited';

	let host = $state<HTMLDivElement | null>(null);
	let status = $state<State>('connecting');
	let ctrl = $state(false);

	let term: Terminal | null = null;
	let fit: FitAddon | null = null;
	let socket: WebSocket | null = null;
	let attempt = 0;
	let timer: ReturnType<typeof setTimeout> | undefined;
	let disposed = false;
	const encoder = new TextEncoder();

	function send(data: string) {
		if (socket?.readyState !== WebSocket.OPEN) return;
		socket.send(encoder.encode(data));
	}

	function input(data: string) {
		if (ctrl && data.length === 1) {
			ctrl = false;
			send(controlKey(data));
			return;
		}
		send(data);
	}

	function resize() {
		if (!term || socket?.readyState !== WebSocket.OPEN) return;
		socket.send(JSON.stringify({ type: 'resize', cols: term.cols, rows: term.rows }));
	}

	function connect() {
		if (disposed || !term) return;
		status = attempt === 0 ? 'connecting' : 'reconnecting';
		const ws = new WebSocket(terminalUrl(sandboxId, session, { cols: term.cols, rows: term.rows }));
		ws.binaryType = 'arraybuffer';
		socket = ws;
		let exited = false;
		ws.onopen = () => {
			attempt = 0;
			status = 'connected';
			// sandboxd replays the scrollback on attach; start from a clean screen.
			term?.reset();
			resize();
		};
		ws.onmessage = (event: MessageEvent<ArrayBuffer | string>) => {
			if (typeof event.data === 'string') {
				try {
					const control = JSON.parse(event.data) as { type?: string; code?: number };
					if (control.type === 'exit') {
						exited = true;
						status = 'exited';
						term?.write(`\r\n\x1b[2m${t('sandbox.terminal.exited')}\x1b[0m\r\n`);
						onexit?.(control.code ?? 0);
					}
				} catch {
					// not control JSON
				}
				return;
			}
			term?.write(new Uint8Array(event.data));
		};
		ws.onclose = () => {
			if (socket !== ws) return;
			socket = null;
			if (disposed || exited) return;
			status = 'reconnecting';
			timer = setTimeout(connect, Math.max(500, retryDelay(attempt++)));
		};
	}

	/** Starts a session again after `exit`. */
	export function restart() {
		attempt = 0;
		connect();
	}

	function pressKey(key: ExtraKey) {
		if (key.ctrl) {
			ctrl = !ctrl;
		} else if (key.sequence) {
			send(key.sequence);
		}
		term?.focus();
	}

	onMount(() => {
		let cleanup = () => {};
		void (async () => {
			const [{ Terminal }, { FitAddon }, { WebLinksAddon }] = await Promise.all([
				import('@xterm/xterm'),
				import('@xterm/addon-fit'),
				import('@xterm/addon-web-links')
			]);
			if (disposed || !host) return;
			term = new Terminal({
				cursorBlink: true,
				fontFamily: 'ui-monospace, SFMono-Regular, Menlo, Consolas, monospace',
				fontSize: 13,
				scrollback: 5000,
				theme: { background: '#0b0d12', foreground: '#e6e6e6' }
			});
			fit = new FitAddon();
			term.loadAddon(fit);
			term.loadAddon(
				new WebLinksAddon((_event, uri) => window.open(uri, '_blank', 'noopener,noreferrer'))
			);
			term.open(host);
			fit.fit();
			term.onData(input);
			term.onResize(resize);
			const observer = new ResizeObserver(() => {
				try {
					fit?.fit();
				} catch {
					// hidden
				}
			});
			observer.observe(host);
			connect();
			cleanup = () => {
				observer.disconnect();
				term?.dispose();
			};
		})();
		return () => {
			disposed = true;
			clearTimeout(timer);
			socket?.close();
			cleanup();
		};
	});
</script>

<div
	class={cn('flex min-h-0 flex-col overflow-hidden rounded-md bg-[#0b0d12]', className)}
	data-testid="terminal"
	data-status={status}
>
	<div class="min-h-0 flex-1 p-1" bind:this={host}></div>
	{#if status !== 'connected'}
		<div
			class="flex items-center justify-between gap-2 border-t border-white/10 px-2 py-1 text-xs text-white/70"
			role="status"
		>
			<span>{t(`sandbox.terminal.${status}`)}</span>
			{#if status === 'exited'}
				<button type="button" class="underline" onclick={restart}>
					{t('sandbox.terminal.restart')}
				</button>
			{/if}
		</div>
	{/if}
	<!-- Keys a phone keyboard lacks (spec 09 §7); shown on touch screens. -->
	<div
		class="hidden gap-1 overflow-x-auto border-t border-white/10 p-1 [@media(pointer:coarse)]:flex"
		aria-label={t('sandbox.terminal.keys')}
		role="toolbar"
	>
		{#each extraKeys as key (key.label)}
			<button
				type="button"
				class={cn(
					'min-w-10 rounded bg-white/10 px-2 py-1 font-mono text-xs text-white',
					key.ctrl && ctrl && 'bg-white/40'
				)}
				aria-pressed={key.ctrl ? ctrl : undefined}
				onclick={() => pressKey(key)}
			>
				{key.label}
			</button>
		{/each}
	</div>
</div>
