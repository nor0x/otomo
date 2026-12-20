import { api, unwrap, type Schemas } from './client.ts';

// otomo's OpenUI library (spec 27 §5.7): its versions and the size of the "Interactive UI" prompt section.

export type OpenUiLibrary = Schemas['OpenUiLibraryDto'];
export type UiSettings = Schemas['UiSettings'];

export const openUiQueryKeys = { library: ['openui', 'library'] as const };

export const defaultUiSettings: Required<UiSettings> = { inline: false, maxRepairs: 1 };

export function getOpenUiLibrary(): Promise<OpenUiLibrary> {
	return unwrap(api.GET('/api/openui/library'));
}

/** "Save as artifact": block `index` of the assistant message at `seq` becomes a new `openui` artifact of the thread. */
export function saveUiBlockAsArtifact(
	threadId: string,
	seq: number,
	index: number,
	title?: string
): Promise<Schemas['ArtifactDetailDto']> {
	return unwrap(
		api.POST('/api/threads/{id}/entries/{seq}/ui-blocks/{index}/artifact', {
			params: { path: { id: threadId, seq, index } },
			body: { title: title ?? null }
		})
	);
}
