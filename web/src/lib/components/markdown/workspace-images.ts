import { mount, unmount } from 'svelte';
import { getConnection } from '#lib/api/client.ts';
import type { MessageImage } from '#lib/api/threads.ts';
import ServerImage from '#lib/components/common/server-image.svelte';

// Workspace images in messages (spec 19 §6.3): the renderer leaves `![chart](chart.png)` as text, because a sandbox path
// is no URL. The server copied the images it found when it sealed the message; those replace their text here. Everything
// else (missing files, paths outside the workspace, a message still streaming) stays text.

/** Shows `images` in the placeholders of one rendered block; returns a function that puts the text back. */
export function mountWorkspaceImages(root: HTMLElement, images: MessageImage[]): () => void {
	const bySource = new Map(images.map((image) => [image.source, image.file]));
	const shown: { node: HTMLElement; text: string; component: Record<string, unknown> }[] = [];
	for (const node of root.querySelectorAll<HTMLElement>('.md-image[data-src]')) {
		const file = bySource.get(node.dataset.src ?? '');
		if (!file) continue;
		const text = node.textContent ?? '';
		node.textContent = '';
		const component = mount(ServerImage, {
			target: node,
			props: {
				url: `${getConnection().baseUrl}/api/files/${file.fileId}`,
				alt: node.dataset.alt || file.fileName,
				class: 'max-h-80 max-w-full rounded-md border object-contain'
			}
		});
		shown.push({ node, text, component });
	}
	return () => {
		for (const { node, text, component } of shown) {
			void unmount(component);
			node.textContent = text;
		}
	};
}
