<script lang="ts">
	import { encode } from 'uqr';

	/**
	 * A QR code of `text`, drawn as one SVG path (no inline HTML, D38's CSP allows it). Error correction M, a quiet zone
	 * of 4 modules as the standard asks; dark modules in black on white in both themes, so every scanner reads it.
	 */
	let { text, label, size = 192 }: { text: string; label: string; size?: number } = $props();

	const qr = $derived(encode(text, { ecc: 'M', border: 4 }));
	const path = $derived(
		qr.data.flatMap((row, y) => row.map((dark, x) => (dark ? `M${x} ${y}h1v1h-1z` : ''))).join('')
	);
</script>

<svg
	role="img"
	aria-label={label}
	width={size}
	height={size}
	viewBox="0 0 {qr.size} {qr.size}"
	shape-rendering="crispEdges"
	data-testid="qr-code"
	data-modules={qr.size}
>
	<rect width={qr.size} height={qr.size} fill="#ffffff" />
	<path d={path} fill="#000000" />
</svg>
