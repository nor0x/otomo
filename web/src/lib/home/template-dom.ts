import type { GridBlock } from './design.ts';
import { findAgent, routeFor } from './intents.ts';

// Turning sanitized template output into what the surface shows (spec 26 §5.5, §6.6): `<otomo-link>` becomes an
// `<a>` to a named route (or an external link that asks first), every `<a href="https://…">` asks first, and every
// `<otomo-block>` gets a stable key so that a re-render keeps its mounted component.

/** Attributes a block element has that are not options (the server's `HomeCatalog.CommonBlockAttributes`). */
const blockAttributes = new Set(['type', 'title', 'frame', 'class', 'id', 'style']);

/** Attributes copied from `<otomo-link>` to its `<a>`. */
const linkAttributes = new Set([
	'class',
	'id',
	'style',
	'title',
	'role',
	'lang',
	'dir',
	'hidden',
	'tabindex'
]);

/** Marks links that open outside otomo: a click asks first (§6.6). */
export const externalAttribute = 'data-home-external';

const camel = (name: string) => name.replace(/-([a-z])/g, (_, c: string) => c.toUpperCase());

/** An attribute value as an option: numbers, booleans and JSON arrays/objects as such; `a, b` lists stay text. */
export function optionValue(value: string): unknown {
	const v = value.trim();
	if (v === 'true') return true;
	if (v === 'false') return false;
	if (v !== '' && /^-?\d+(\.\d+)?$/.test(v)) return Number(v);
	if (v.startsWith('[') || v.startsWith('{')) {
		try {
			return JSON.parse(v) as unknown;
		} catch {
			return value;
		}
	}
	return value;
}

/** Block options that are lists in the catalog: a template may write them as `a, b`. */
const listOptions = new Set(['groups', 'agents', 'show', 'actions', 'prompts']);

/** The block an `<otomo-block>` element describes. */
export function blockOf(element: Element): GridBlock {
	const options: Record<string, unknown> = {};
	for (const attribute of element.attributes) {
		const name = attribute.name;
		if (blockAttributes.has(name) || name.startsWith('data-') || name.startsWith('aria-')) continue;
		const option = camel(name);
		let value = optionValue(attribute.value);
		if (listOptions.has(option) && typeof value === 'string')
			value = value
				.split(',')
				.map((item) => item.trim())
				.filter(Boolean);
		options[option] = value;
	}
	const frame = element.getAttribute('frame');
	return {
		id: element.getAttribute('data-home-key') ?? element.id,
		type: element.getAttribute('type') ?? '',
		x: 0,
		y: 0,
		w: 12,
		h: 'auto',
		title: element.getAttribute('title') ?? undefined,
		frame: frame === 'bare' || frame === 'none' ? frame : 'card',
		options
	};
}

/**
 * Prepares sanitized output for the surface. `agents` resolves `agent="@slug"` in links. Blocks get `data-home-key`
 * (their `id`, else type and position among blocks of that type) and an `id` from it, which the morph keys on.
 */
export function prepare(
	fragment: DocumentFragment,
	agents: readonly { id: string; slug: string }[] | null
): DocumentFragment {
	const document = fragment.ownerDocument;
	for (const link of [...fragment.querySelectorAll('otomo-link')]) {
		const a = document.createElement('a');
		for (const attribute of link.attributes)
			if (
				linkAttributes.has(attribute.name) ||
				attribute.name.startsWith('data-') ||
				attribute.name.startsWith('aria-')
			)
				a.setAttribute(attribute.name, attribute.value);
		const href = link.getAttribute('href');
		const to = link.getAttribute('to');
		if (to) {
			const agentRef = link.getAttribute('agent');
			const agent = findAgent(agents, agentRef)?.id ?? agentRef;
			const id =
				link.getAttribute('thread') ??
				link.getAttribute('artifact') ??
				link.getAttribute('job') ??
				link.getAttribute('base');
			const path = routeFor(to, { agent, id });
			if (path) a.setAttribute('href', path);
		} else if (href?.startsWith('https:')) {
			a.setAttribute('href', href);
		}
		a.append(...link.childNodes);
		link.replaceWith(a);
	}
	for (const a of fragment.querySelectorAll('a[href]')) {
		if (a.getAttribute('href')!.startsWith('https:')) {
			a.setAttribute(externalAttribute, '');
			a.setAttribute('rel', 'noopener noreferrer');
		}
	}
	const counts = new Map<string, number>();
	const used = new Set<string>();
	for (const block of fragment.querySelectorAll('otomo-block')) {
		const type = block.getAttribute('type') ?? '';
		const n = counts.get(type) ?? 0;
		counts.set(type, n + 1);
		let key = block.id || `${type}-${n}`;
		while (used.has(key)) key += '-';
		used.add(key);
		block.setAttribute('data-home-key', key);
		block.id = `home-block-${key}`;
	}
	return fragment;
}

/** The attributes of a block element that make up its props, to compare renders. */
export function blockSignature(element: Element): string {
	return [...element.attributes]
		.filter((a) => a.name !== 'class' && a.name !== 'style')
		.map((a) => `${a.name}=${a.value}`)
		.sort()
		.join('\n');
}
