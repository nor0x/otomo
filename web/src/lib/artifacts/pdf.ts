import workerUrl from 'pdfjs-dist/build/pdf.worker.min.mjs?url';

// pdf.js (spec 14 §7), loaded on first use. Only rendering: no annotation layer, no forms, no XFA, no scripting.

/** Pages rendered at most (a longer PDF says so and can be downloaded). */
export const maxPages = 50;

type PdfJs = typeof import('pdfjs-dist');
let pdfjs: Promise<PdfJs> | undefined;

function load(): Promise<PdfJs> {
	pdfjs ??= import('pdfjs-dist').then((lib) => {
		lib.GlobalWorkerOptions.workerSrc = workerUrl;
		return lib;
	});
	return pdfjs;
}

/** Renders the pages of `data` as canvases into `element`, one after another. */
export async function renderPdf(
	element: HTMLElement,
	data: ArrayBuffer,
	signal: AbortSignal,
	progress: (pages: number, rendered: number) => void
): Promise<void> {
	const lib = await load();
	const task = lib.getDocument({
		data: new Uint8Array(data),
		enableXfa: false,
		stopAtErrors: false
	});
	signal.addEventListener('abort', () => void task.destroy(), { once: true });
	const pdf = await task.promise;
	const count = Math.min(pdf.numPages, maxPages);
	progress(pdf.numPages, 0);
	const width = Math.max(320, element.clientWidth || 800);
	for (let number = 1; number <= count && !signal.aborted; number++) {
		const page = await pdf.getPage(number);
		const base = page.getViewport({ scale: 1 });
		const scale = Math.min(2, width / base.width);
		const ratio = window.devicePixelRatio || 1;
		const viewport = page.getViewport({ scale: scale * ratio });
		const canvas = document.createElement('canvas');
		canvas.width = Math.floor(viewport.width);
		canvas.height = Math.floor(viewport.height);
		canvas.style.width = `${Math.floor(viewport.width / ratio)}px`;
		canvas.style.maxWidth = '100%';
		canvas.className = 'rounded border bg-white shadow-sm';
		canvas.dataset.page = String(number);
		element.append(canvas);
		await page.render({ canvas, viewport }).promise;
		progress(pdf.numPages, number);
	}
}
