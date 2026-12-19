<script lang="ts">
	import { Idiomorph } from 'idiomorph';
	import { getAllContexts, mount, onDestroy, unmount } from 'svelte';
	import { homeDataContext } from '#lib/home/data.svelte.ts';
	import type { GridBlock } from '#lib/home/design.ts';
	import { TemplateSanitizer, type TemplateAllowList } from '#lib/home/sanitize.ts';
	import {
		createTemplateEngine,
		parseTemplate,
		renderTemplate,
		TemplateError
	} from '#lib/home/template.ts';
	import { blockOf, blockSignature, externalAttribute, prepare } from '#lib/home/template-dom.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import HomeBlock from './home-block.svelte';

	// A template design (spec 26 §6.1 step 5): liquidjs renders the template with the home data and the design's
	// options, the allow-list sanitizer cleans the output, links become routes or ask first, and `<otomo-block>`
	// elements get mounted blocks. Data changes re-render at most 4 times a second with a keyed morph, so mounted
	// blocks keep their state, focus and scroll.

	let {
		source,
		options = {},
		allowList,
		assets = {},
		onerror,
		onexternal
	}: {
		source: string;
		options?: Record<string, unknown>;
		allowList: TemplateAllowList;
		assets?: Record<string, string>;
		/** The template cannot be shown: the page falls back to Room with the reason. */
		onerror: (reason: string) => void;
		/** A click on an external link: the host asks before opening it (§6.6). */
		onexternal: (url: string) => void;
	} = $props();

	const contexts = getAllContexts();
	const home = homeDataContext();
	const engine = createTemplateEngine({
		relativeTime: (iso) => ago(iso),
		statusLabel: (status) => {
			const label = t(`agents.status.${status}` as MessageKey);
			return label.startsWith('agents.status.') ? status : label;
		}
	});
	const parsed = $derived.by(() => {
		try {
			return parseTemplate(engine, source);
		} catch (error) {
			return error instanceof TemplateError ? error : new TemplateError(String(error));
		}
	});
	// svelte-ignore state_referenced_locally
	const sanitizer = new TemplateSanitizer(allowList);

	let container = $state<HTMLElement>();
	interface Mounted {
		instance: ReturnType<typeof mount>;
		props: { block: GridBlock };
		signature: string;
	}
	// Bookkeeping of mounted blocks, not rendered.
	// eslint-disable-next-line svelte/prefer-svelte-reactivity
	const mounted = new Map<Element, Mounted>();

	$effect(() => {
		if (parsed instanceof TemplateError) return;
		return home.use(parsed.scopes);
	});

	// Render, throttled to 4 a second; the latest data wins.
	let last = 0;
	let timer: ReturnType<typeof setTimeout> | undefined;
	$effect(() => {
		if (parsed instanceof TemplateError) {
			onerror(parsed.message);
			return;
		}
		const template = parsed;
		const data = $state.snapshot(home.data);
		const values = $state.snapshot(options);
		const run = () => {
			last = performance.now();
			timer = undefined;
			try {
				apply(renderTemplate(engine, template, data, values), data.agents);
			} catch (error) {
				onerror(error instanceof Error ? error.message : String(error));
			}
		};
		clearTimeout(timer);
		const wait = 250 - (performance.now() - last);
		if (wait <= 0) run();
		else timer = setTimeout(run, wait);
	});

	function apply(html: string, agents: Parameters<typeof prepare>[1]) {
		const target = container;
		if (!target) return;
		const fragment = prepare(sanitizer.sanitize(html, { asset: (path) => assets[path] }), agents);
		void Idiomorph.morph(target, fragment, {
			morphStyle: 'innerHTML',
			callbacks: {
				beforeNodeMorphed(oldNode, newNode) {
					if (!(oldNode instanceof Element) || oldNode.localName !== 'otomo-block') return true;
					const entry = mounted.get(oldNode);
					if (!entry || !(newNode instanceof Element)) return true;
					if (newNode.getAttribute('type') !== oldNode.getAttribute('type')) {
						// Another block in the same place: start it afresh.
						release(oldNode);
						return true;
					}
					// The same block: its children are the component's; only its attributes follow the template.
					for (const name of ['class', 'style']) {
						const value = newNode.getAttribute(name);
						if (value === null) oldNode.removeAttribute(name);
						else oldNode.setAttribute(name, value);
					}
					const signature = blockSignature(newNode);
					if (signature !== entry.signature) {
						for (const attribute of [...oldNode.attributes])
							if (!newNode.hasAttribute(attribute.name)) oldNode.removeAttribute(attribute.name);
						for (const attribute of newNode.attributes)
							oldNode.setAttribute(attribute.name, attribute.value);
						entry.signature = signature;
						entry.props.block = blockOf(oldNode);
					}
					return false;
				},
				beforeNodeRemoved(node) {
					if (node instanceof Element)
						for (const element of [...mounted.keys()])
							if (node === element || node.contains(element)) release(element);
					return true;
				}
			}
		});
		for (const element of [...mounted.keys()]) if (!target.contains(element)) release(element);
		for (const element of target.querySelectorAll('otomo-block')) {
			if (mounted.has(element)) continue;
			element.replaceChildren();
			const props = $state({ block: blockOf(element) });
			const instance = mount(HomeBlock, { target: element, props, context: contexts });
			mounted.set(element, { instance, props, signature: blockSignature(element) });
		}
	}

	function release(element: Element) {
		const entry = mounted.get(element);
		if (!entry) return;
		mounted.delete(element);
		void unmount(entry.instance);
	}

	function click(event: MouseEvent) {
		const link = (event.target as Element | null)?.closest?.(`a[${externalAttribute}]`);
		if (!link || !container?.contains(link)) return;
		event.preventDefault();
		onexternal(link.getAttribute('href') ?? '');
	}

	onDestroy(() => {
		clearTimeout(timer);
		for (const element of [...mounted.keys()]) release(element);
	});
</script>

<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div
	bind:this={container}
	class="home-template"
	data-home-template
	data-testid="home-template"
	onclick={click}
></div>

<style>
	.home-template :global(otomo-block) {
		display: flex;
		flex-direction: column;
		min-width: 0;
	}
</style>
