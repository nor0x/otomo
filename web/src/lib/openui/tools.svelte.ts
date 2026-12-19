import { fetchArtifactResource } from '#lib/api/artifacts.ts';
import type { HomeScope } from '#lib/api/home.ts';
import { HomeDataClient } from '#lib/home/data.svelte.ts';
import { useHub } from '#lib/realtime/hub.svelte.ts';
import { parseCsv } from './csv.ts';
import { artifactDataUrl, dataPath, type OpenUiHost } from './host.ts';

// The query tools of programs (spec 27 §5.6, D77): read-only, otomo's own, never MCP. `home.<scope>` reads the
// spec 26 home data client (live from realtime events, fetched at most every 2 s), so a program's refresh costs
// no requests of its own; `file` reads a data file of the shown artifact version, which never changes, once.

export type OpenUiToolFunction = (args: Record<string, unknown>) => Promise<unknown>;
export type OpenUiTools = Record<string, OpenUiToolFunction>;

export const homeToolScopes = ['agents', 'inbox', 'threads', 'jobs', 'artifacts', 'usage'] as const;
type HomeToolScope = (typeof homeToolScopes)[number] & HomeScope;

let shared: HomeDataClient | undefined;

/** The home data client of programs, made on first use from the app's realtime hub. */
function homeData(): HomeDataClient {
	shared ??= new HomeDataClient(useHub());
	return shared;
}

/** Resolves once the client has `scope`, or rejects with its load error. */
function loaded(client: HomeDataClient, scope: HomeToolScope): Promise<unknown> {
	return new Promise((resolve, reject) => {
		const stop = $effect.root(() => {
			$effect(() => {
				const value = client.data[scope];
				const error = client.errors[scope];
				if (value !== null && value !== undefined) {
					queueMicrotask(stop);
					resolve(value);
				} else if (error) {
					queueMicrotask(stop);
					reject(new Error(error));
				}
			});
		});
	});
}

/**
 * The tools of one rendered program. Returns the tools and a release for the home scopes they registered; a tool
 * not in the table is not there, so the renderer reports `tool-not-found`.
 */
export function createOpenUiTools(
	host: OpenUiHost,
	client: () => HomeDataClient = homeData
): { tools: OpenUiTools; release: () => void } {
	const releases: (() => void)[] = [];
	// Bookkeeping, not rendered.
	// eslint-disable-next-line svelte/prefer-svelte-reactivity
	const used = new Set<HomeToolScope>();
	const tools: OpenUiTools = {};

	for (const scope of homeToolScopes) {
		tools[`home.${scope}`] = async () => {
			const home = client();
			if (!used.has(scope)) {
				used.add(scope);
				releases.push(home.use([scope]));
			}
			return { [scope]: $state.snapshot(await loaded(home, scope)) };
		};
	}

	if (host.artifact) {
		// eslint-disable-next-line svelte/prefer-svelte-reactivity
		const files = new Map<string, Promise<unknown>>();
		tools.file = (args) => {
			const path = typeof args.path === 'string' ? dataPath(args.path) : null;
			const url = path ? artifactDataUrl(host, path) : null;
			if (!path || !url)
				return Promise.reject(new Error('Only data/… files of this artifact can be read.'));
			let result = files.get(path);
			if (!result) {
				result = fetchArtifactResource(url)
					.then((response) => {
						if (!response.ok) throw new Error(`${path}: ${response.status}`);
						return response.text();
					})
					.then((text) =>
						path.toLowerCase().endsWith('.csv') ? parseCsv(text) : (JSON.parse(text) as unknown)
					);
				result.catch(() => files.delete(path));
				files.set(path, result);
			}
			return result;
		};
	}

	return {
		tools: new Proxy(tools, {
			get(target, name) {
				if (typeof name !== 'string') return undefined;
				return Object.hasOwn(target, name) ? target[name] : undefined;
			}
		}),
		release: () => releases.splice(0).forEach((off) => off())
	};
}
