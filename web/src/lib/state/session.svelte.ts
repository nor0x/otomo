import type { Schemas } from '#lib/api/client.ts';

export type Meta = Schemas['MetaDto'];
export type Me = Schemas['MeDto'];

/** The signed-in user and server info, filled by the root layout load. */
class Session {
	meta = $state<Meta | null>(null);
	me = $state<Me | null>(null);
}

export const session = new Session();
