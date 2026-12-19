// The only module that loads avatomo, from avatomo/ at the repository root (spec 23 §5.3, D74). avatomo.js is a UMD
// file: in the browser build it is an ES module without exports, and importing it sets globalThis.Avatomo and defines
// <avatomo-face>; where a CommonJS `module` exists (Vitest in Node) it fills module.exports instead. This module hands
// out either, typed (TypeScript resolves the import to avatomo.d.ts next to it).
import * as loaded from '../../../../avatomo/avatomo.js';
import type { Avatomo as AvatomoApi } from '../../../../avatomo/avatomo.d.ts';

export type {
	AvatomoAvatar,
	AvatomoGaze,
	AvatomoLook,
	AvatomoLookOptions,
	AvatomoMood,
	AvatomoReaction,
	AvatomoTraits
} from '../../../../avatomo/avatomo.d.ts';

function resolve(): AvatomoApi {
	const global = (globalThis as unknown as { Avatomo?: AvatomoApi }).Avatomo;
	if (global) return global;
	const exported = loaded as unknown as Partial<AvatomoApi> & { default?: AvatomoApi };
	if (typeof exported.toSVG === 'function') return exported as AvatomoApi;
	if (exported.default) return exported.default;
	throw new Error('avatomo did not load');
}

export const Avatomo = resolve();
