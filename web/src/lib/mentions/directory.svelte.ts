import { SvelteMap } from 'svelte/reactivity';
import { effectiveSeed } from '#lib/avatars/seeds.ts';

// The agents `@slug` chips in rendered messages link to (spec 23 §7.6). The chat fills it from `GET /api/agents`;
// rendered markdown reads it when it adds the chips.

export interface DirectoryAgent {
	id: string;
	name: string;
	slug: string;
	description: string;
	seed: string;
	/** The avatar's base color (hex), or null. */
	color: string | null;
}

const agents = new SvelteMap<string, DirectoryAgent>();
const byId = new SvelteMap<string, DirectoryAgent>();

export function setMentionDirectory(
	list: readonly {
		id: string;
		name: string;
		slug: string;
		description?: string;
		appearance: { avatarSeed?: string | null; color?: string | null };
	}[]
): void {
	agents.clear();
	byId.clear();
	for (const a of list) {
		const color = a.appearance.color ?? '';
		const entry: DirectoryAgent = {
			id: a.id,
			name: a.name,
			slug: a.slug,
			description: a.description ?? '',
			seed: effectiveSeed(a.appearance.avatarSeed, a.id),
			color: /^#[0-9a-f]{3,8}$/i.test(color) ? color : null
		};
		agents.set(a.slug.toLowerCase(), entry);
		byId.set(a.id, entry);
	}
}

export function agentBySlug(slug: string): DirectoryAgent | undefined {
	return agents.get(slug.toLowerCase());
}

export function agentById(id: string): DirectoryAgent | undefined {
	return byId.get(id);
}
