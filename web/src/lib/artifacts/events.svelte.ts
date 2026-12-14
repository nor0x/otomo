import { onMount } from 'svelte';
import { useQueryClient } from '@tanstack/svelte-query';
import { artifactEvents, artifactQueryKeys, type ArtifactEvent } from '#lib/api/artifacts.ts';
import { useHub } from '#lib/realtime/hub.svelte.ts';

/**
 * Keeps artifact queries current (spec 14 §7): `artifact.published`, `artifact.updated` and `artifact.deleted` arrive
 * on the workspace topic, which every client receives. Call it while a component initializes.
 */
export function followArtifactEvents(): void {
	const hub = useHub();
	const queryClient = useQueryClient();

	function refresh(id?: string) {
		void queryClient.invalidateQueries({ queryKey: ['artifacts', 'list'] });
		if (!id) {
			void queryClient.invalidateQueries({
				predicate: (q) =>
					q.queryKey[0] === 'artifacts' && q.queryKey[1] !== 'list' && q.queryKey.length <= 4
			});
			return;
		}
		void queryClient.invalidateQueries({ queryKey: artifactQueryKeys.detail(id), exact: true });
		// Version metadata (a preview arrived); file texts never change.
		void queryClient.invalidateQueries({
			predicate: (q) =>
				q.queryKey[0] === 'artifacts' && q.queryKey[1] === id && q.queryKey.length === 4
		});
	}

	onMount(() => {
		const offs = artifactEvents.map((type) =>
			hub.on<ArtifactEvent>(type, (event) => refresh(event.data.artifactId))
		);
		offs.push(hub.onResynced(() => refresh()));
		return () => {
			for (const off of offs) off();
		};
	});
}
