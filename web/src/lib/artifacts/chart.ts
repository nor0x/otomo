import { artifactFileUrl, fetchArtifactResource } from '#lib/api/artifacts.ts';
import { resolveRelative } from './files.ts';

// Chart artifacts (spec 14 §7, D14): a Vega-Lite spec rendered with vega-embed, loaded on first use. The spec is
// untrusted: expressions run in Vega's interpreter (no `eval`), the action menu (which can send the spec to the
// online editor) is off, and data may only come from files of the same version.

/** Where a chart's data or image reference points: a file of the version, or nothing. */
export function chartResource(
	artifactId: string,
	version: number,
	specPath: string,
	reference: string
): string | null {
	const path = resolveRelative(specPath, reference);
	return path ? artifactFileUrl(artifactId, version, path) : null;
}

/** A link target (`href` channel): only absolute http(s) URLs. */
export function chartLink(reference: string): string | null {
	try {
		const url = new URL(reference);
		return url.protocol === 'https:' || url.protocol === 'http:' ? url.href : null;
	} catch {
		return null;
	}
}

interface LoaderOptions {
	context?: string;
}

/** A Vega loader that reads only files of the version, through the API (cookie or bearer token). */
export function chartLoader(artifactId: string, version: number, specPath: string) {
	const sanitize = (uri: string, options?: LoaderOptions) => {
		if (options?.context === 'href') {
			const href = chartLink(uri);
			if (!href) return Promise.reject(new Error('Blocked link.'));
			return Promise.resolve({ href, target: '_blank', rel: 'noopener noreferrer' });
		}
		const href = chartResource(artifactId, version, specPath, uri);
		return href ? Promise.resolve({ href }) : Promise.reject(new Error('Blocked data URL.'));
	};
	const http = async (href: string) => (await fetchArtifactResource(href)).text();
	return {
		options: {},
		sanitize,
		http,
		file: () => Promise.reject(new Error('No file access.')),
		load: async (uri: string, options?: LoaderOptions) => http((await sanitize(uri, options)).href)
	};
}

/** The spec of a chart file, or `ok: false` when it is not JSON. */
export function parseSpec(text: string): { ok: true; spec: unknown } | { ok: false } {
	try {
		return { ok: true, spec: JSON.parse(text) as unknown };
	} catch {
		return { ok: false };
	}
}

/** A Vega loader that loads nothing: charts of OpenUI programs carry their data inline (spec 27 §4.3). */
export function inlineOnlyLoader() {
	const sanitize = (uri: string, options?: LoaderOptions) => {
		if (options?.context === 'href') {
			const href = chartLink(uri);
			if (!href) return Promise.reject(new Error('Blocked link.'));
			return Promise.resolve({ href, target: '_blank', rel: 'noopener noreferrer' });
		}
		return Promise.reject(new Error('Blocked data URL.'));
	};
	const blocked = () => Promise.reject(new Error('No data access.'));
	return { options: {}, sanitize, http: blocked, file: blocked, load: blocked };
}

/** Renders a Vega-Lite spec into `element`; returns a function that frees the view. */
export async function renderChart(
	element: HTMLElement,
	spec: unknown,
	source: { artifactId: string; version: number; path: string } | null,
	dark: boolean,
	options: { renderer?: 'canvas' | 'svg' } = {}
): Promise<() => void> {
	const { default: embed } = await import('vega-embed');
	const result = await embed(element, spec as never, {
		mode: 'vega-lite',
		ast: true,
		actions: false,
		renderer: options.renderer ?? 'canvas',
		theme: dark ? 'dark' : undefined,
		loader: (source
			? chartLoader(source.artifactId, source.version, source.path)
			: inlineOnlyLoader()) as never
	});
	return () => result.finalize();
}
