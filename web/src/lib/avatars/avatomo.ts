// The only module that loads the vendored avatomo (spec 23 §5.3, D64). avatomo.js is a UMD file: in the browser build it
// is an ES module without exports, and importing it sets globalThis.Avatomo and defines <avatomo-face>; where a
// CommonJS `module` exists (Vitest in Node) it fills module.exports instead. This module hands out either, typed.
import * as vendored from '#lib/vendor/avatomo/avatomo.js';
import type { Avatomo as AvatomoApi } from '#lib/vendor/avatomo/avatomo.d.ts';

export type {
	AvatomoAvatar,
	AvatomoGaze,
	AvatomoMood,
	AvatomoReaction,
	AvatomoTraits
} from '#lib/vendor/avatomo/avatomo.d.ts';

function resolve(): AvatomoApi {
	const global = (globalThis as unknown as { Avatomo?: AvatomoApi }).Avatomo;
	if (global) return global;
	const exported = vendored as unknown as Partial<AvatomoApi> & { default?: AvatomoApi };
	if (typeof exported.toSVG === 'function') return exported as AvatomoApi;
	if (exported.default) return exported.default;
	throw new Error('avatomo did not load');
}

export const Avatomo = resolve();
