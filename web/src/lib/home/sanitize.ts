import createDOMPurify, { type DOMPurify } from 'dompurify';
import { sanitizeStyle } from './css.ts';

// The client sanitizer of spec 26 §8.2 (D70): what a template renders goes through DOMPurify configured from the one
// allow-list the server also checks with (`Home/Catalog/template-allowlist.json`, served in the catalog). Nothing a
// template outputs can run script: no `<script>`, `<style>`, event handlers, `javascript:` or other URLs than `https:`
// links and the pack's assets.

/** The allow-list as the catalog serves it. */
export interface TemplateAllowList {
	elements: string[];
	svgElements: string[];
	globalAttributes: string[];
	attributePrefixes: string[];
	elementAttributes: Record<string, string[]>;
	svgAttributes: string[];
	urlAttributes: Record<string, string[]>;
	customElements: Record<string, { required?: string[]; anyAttribute?: boolean }>;
	forbiddenAttributeValues: Record<string, string[]>;
}

export interface SanitizeOptions {
	/** The URL of a file of the design's pack (`assets/…`), or undefined when the pack has no such file. */
	asset(path: string): string | undefined;
}

const svgNamespace = 'http://www.w3.org/2000/svg';

/** The value without whitespace and control characters, which browsers skip in a URL's scheme. */
const withoutControls = (value: string) =>
	[...value].filter((ch) => ch.charCodeAt(0) > 0x20).join('');

/** Attributes whose value a browser may load or follow. */
const urlLike = new Set(['href', 'src', 'srcset', 'from', 'to', 'values', 'by']);

/** A sanitizer for one allow-list; reuse it for every render. */
export class TemplateSanitizer {
	readonly #purify: DOMPurify;
	readonly #allow: TemplateAllowList;
	#options: SanitizeOptions = { asset: () => undefined };

	constructor(allow: TemplateAllowList) {
		this.#allow = allow;
		// Its own instance: hooks must not change how the rest of the app sanitizes markdown.
		this.#purify = createDOMPurify();
		const globals = new Set(allow.globalAttributes);
		const svgAttributes = new Set(allow.svgAttributes);
		const svgElements = new Set(allow.svgElements);
		const urlRules = new Map(Object.entries(allow.urlAttributes));
		const forbidden = new Map(Object.entries(allow.forbiddenAttributeValues));

		this.#purify.addHook('uponSanitizeAttribute', (node, data) => {
			const element = node;
			const tag = element.localName.toLowerCase();
			const name = data.attrName.toLowerCase();
			const plain = name.replace(/^xlink:/, '');
			const svg = element.namespaceURI === svgNamespace && svgElements.has(tag);
			const custom = allow.customElements[tag];
			// Event handlers never, whatever the element.
			if (name.startsWith('on')) return this.#drop(data);
			const known =
				globals.has(name) ||
				allow.attributePrefixes.some((prefix) => name.startsWith(prefix)) ||
				(custom?.anyAttribute ?? false) ||
				(svg ? svgAttributes.has(plain) : (allow.elementAttributes[tag]?.includes(name) ?? false));
			if (!known) return this.#drop(data);

			const value = data.attrValue;
			if (forbidden.get(`${tag}/${plain}`)?.includes(value.trim().toLowerCase()))
				return this.#drop(data);
			if (svg && plain === 'href' && tag !== 'use') return this.#drop(data);
			if (urlLike.has(plain) && /^(javascript|vbscript|data):/i.test(withoutControls(value)))
				return this.#drop(data);

			if (name === 'style') {
				const clean = sanitizeStyle(value, (path) => this.#options.asset(path));
				if (!clean) return this.#drop(data);
				data.attrValue = clean;
				return;
			}
			// <otomo-link href> opens an https: link, like <a href>.
			const rule =
				urlRules.get(`${tag}/${plain}`) ??
				(tag === 'otomo-link' && name === 'href' ? ['https:'] : undefined);
			if (rule) {
				const urls =
					plain === 'srcset'
						? value.split(',').map((candidate) => candidate.trim().split(/\s+/)[0] ?? '')
						: [value.trim()];
				let rewritten = value;
				for (const url of urls) {
					if (!rule.some((scheme) => url.startsWith(scheme))) return this.#drop(data);
					if (url.startsWith('https:') && !URL.canParse(url)) return this.#drop(data);
					if (url.startsWith('asset:')) {
						const resolved =
							/^asset:assets\/[^\\]+$/.test(url) && !url.includes('..')
								? this.#options.asset(url.slice('asset:'.length))
								: undefined;
						if (!resolved) return this.#drop(data);
						rewritten = rewritten.replace(url, resolved);
					}
				}
				// DOMPurify checks the rewritten URL again (a relative asset URL or an https: link).
				data.attrValue = rewritten;
				return;
			}
			// The attributes of <otomo-block> and <otomo-link> are options (`type="script:radar"`, `format="HH:mm"`),
			// not URLs: the elements are inert and each block checks its options. DOMPurify would drop any value
			// that starts like an unknown URL scheme, so they are kept here.
			if (custom) data.forceKeepAttr = true;
		});
	}

	#drop(data: { keepAttr: boolean }): void {
		data.keepAttr = false;
	}

	/** Sanitizes rendered template HTML into a fragment. */
	sanitize(html: string, options: SanitizeOptions): DocumentFragment {
		this.#options = options;
		const allow = this.#allow;
		const fragment = this.#purify.sanitize(html, {
			ALLOWED_TAGS: [...allow.elements, ...allow.svgElements],
			ALLOWED_ATTR: [
				...allow.globalAttributes,
				...Object.values(allow.elementAttributes).flat(),
				...allow.svgAttributes,
				'xlink:href'
			],
			ALLOW_DATA_ATTR: true,
			ALLOW_ARIA_ATTR: true,
			ALLOW_UNKNOWN_PROTOCOLS: false,
			CUSTOM_ELEMENT_HANDLING: {
				tagNameCheck: (name: string) => Object.hasOwn(allow.customElements, name),
				attributeNameCheck: () => true,
				allowCustomizedBuiltInElements: false
			},
			RETURN_DOM_FRAGMENT: true
		});
		return fragment ?? document.createDocumentFragment();
	}
}
