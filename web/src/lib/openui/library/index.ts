/**
 * The otomo library with its Svelte components (spec 27 §4.3): the definitions of `schema.ts`, in the same order,
 * bound to the components in `../components`. `build.ts` makes the same library without renderers for the
 * generator, so the prompt and what renders cannot drift apart.
 */
import { createLibrary, defineComponent } from '@openuidev/svelte-lang';
import type { Component } from 'svelte';
import {
	LIBRARY_ID,
	ROOT_COMPONENT,
	actions,
	componentGroups,
	definitions,
	functions,
	type ComponentName
} from './schema.ts';

const modules = import.meta.glob<Component>('../components/*.svelte', {
	eager: true,
	import: 'default'
});

function rendererOf(name: ComponentName): Component {
	const component = modules[`../components/${name}.svelte`];
	if (!component) throw new Error(`The OpenUI component ${name} has no Svelte component.`);
	return component;
}

export const otomoLibrary = createLibrary({
	id: LIBRARY_ID,
	root: ROOT_COMPONENT,
	components: (Object.keys(definitions) as ComponentName[]).map((name) =>
		defineComponent({ ...definitions[name], component: rendererOf(name) })
	),
	componentGroups,
	functions,
	actions
});

export type OtomoLibrary = typeof otomoLibrary;
