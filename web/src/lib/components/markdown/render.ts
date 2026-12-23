import DOMPurify from 'dompurify';
import { Marked, type TokenizerAndRendererExtension, type Tokens } from 'marked';
import { t } from '#lib/i18n/t.ts';

// Markdown → sanitized HTML (spec 19 §6.3, §8). Code, math and mermaid are emitted as placeholders that
// enhance.ts fills in lazily; nothing from the model's text executes. Placeholders carry their source as text, never in
// attributes: the sanitizer drops attribute values containing `-->` or `]>` (DOMPurify SAFE_FOR_XML).

function escapeHtml(text: string): string {
	return text
		.replaceAll('&', '&amp;')
		.replaceAll('<', '&lt;')
		.replaceAll('>', '&gt;')
		.replaceAll('"', '&quot;')
		.replaceAll("'", '&#39;');
}

const blockMath: TokenizerAndRendererExtension = {
	name: 'blockMath',
	level: 'block',
	start: (src) => src.indexOf('$$'),
	tokenizer(src) {
		const match = /^\$\$([\s\S]+?)\$\$[^\S\n]*(?:\n|$)/.exec(src);
		if (match) return { type: 'blockMath', raw: match[0], text: match[1].trim() };
		return undefined;
	},
	renderer: (token) => {
		const tex = escapeHtml(String(token.text));
		return `<div class="md-math" data-display="true">${tex}</div>\n`;
	}
};

const inlineMath: TokenizerAndRendererExtension = {
	name: 'inlineMath',
	level: 'inline',
	start: (src) => src.indexOf('$'),
	tokenizer(src) {
		// `$x$`: no space inside the delimiters and no digit right after, so "$5 and $10" stays text.
		const match = /^\$(?!\s)([^$\n]+?)(?<!\s)\$(?!\d)/.exec(src);
		if (match) return { type: 'inlineMath', raw: match[0], text: match[1] };
		return undefined;
	},
	renderer: (token) => {
		const tex = escapeHtml(String(token.text));
		return `<span class="md-math">${tex}</span>`;
	}
};

/** Images load only from otomo itself or data URLs; remote ones become links (no tracking pixels, no leaks). */
export function isLocalImage(src: string): boolean {
	if (src.startsWith('data:image/')) return true;
	try {
		const url = new URL(src, location.href);
		return url.origin === location.origin && url.pathname.startsWith('/api/files/');
	} catch {
		return false;
	}
}

/** `https://…` or `//host/…`: anything else that is not a local image is a path in the agent's workspace, at best. */
function isRemote(href: string): boolean {
	return /^(?:https?:)?\/\//i.test(href);
}

function hostOf(href: string): string | null {
	try {
		const url = new URL(href, location.href);
		return url.protocol === 'http:' || url.protocol === 'https:' ? url.host : null;
	} catch {
		return null;
	}
}

/**
 * `@slug` (spec 23 §7.6): marked here, turned into a chip with the agent's avatar by enhance.ts when the agent exists.
 * Code spans are their own tokens, so mentions in code stay text.
 */
const mention: TokenizerAndRendererExtension = {
	name: 'mention',
	level: 'inline',
	start(src) {
		const match = /(^|[\s([{"'])@[A-Za-z0-9-]{2,64}/.exec(src);
		return match ? match.index + match[1].length : undefined;
	},
	tokenizer(src) {
		const match = /^@([A-Za-z0-9-]{2,64})(?![A-Za-z0-9_-])/.exec(src);
		if (match) return { type: 'mention', raw: match[0], text: match[1].toLowerCase() };
		return undefined;
	},
	renderer: (token) => {
		const slug = escapeHtml(String(token.text));
		return `<span class="md-mention" data-mention="${slug}">@${slug}</span>`;
	}
};

const marked = new Marked({ gfm: true, breaks: false });
marked.use({
	extensions: [blockMath, inlineMath, mention],
	renderer: {
		code({ text, lang }: Tokens.Code) {
			const language = (lang ?? '').trim().split(/\s+/)[0].toLowerCase();
			if (language === 'mermaid') {
				return `<div class="md-mermaid"><pre><code>${escapeHtml(text)}</code></pre></div>\n`;
			}
			const label = escapeHtml(language || 'text');
			return (
				`<div class="md-code" data-lang="${label}"><div class="md-code-bar"><span>${label}</span>` +
				`<button type="button" class="md-copy" data-copy aria-label="${escapeHtml(t('markdown.copyCode'))}">${escapeHtml(t('markdown.copy'))}</button></div>` +
				`<pre><code class="language-${label}">${escapeHtml(text)}</code></pre></div>\n`
			);
		},
		image({ href, text }: Tokens.Image) {
			if (isLocalImage(href)) return false; // the default renderer
			if (!isRemote(href)) {
				// Text, until workspace-images.ts finds the server's copy of the file.
				const label = escapeHtml(t('markdown.image', { alt: text || href }));
				return `<span class="md-image" data-src="${escapeHtml(href)}" data-alt="${escapeHtml(text)}">${label}</span>`;
			}
			const host = hostOf(href) ?? '';
			return `<a href="${escapeHtml(href)}" class="md-image-link">${escapeHtml(t('markdown.image', { alt: text || host }))}</a>`;
		}
	}
});

const purify = DOMPurify();
purify.addHook('afterSanitizeAttributes', (node) => {
	if (node.tagName === 'A' && node.hasAttribute('href')) {
		node.setAttribute('rel', 'noopener noreferrer');
		const href = node.getAttribute('href') ?? '';
		const host = hostOf(href);
		if (host && host !== location.host) {
			node.setAttribute('target', '_blank');
			node.setAttribute('title', host);
		}
	}
	if (node.tagName === 'IMG') {
		const src = node.getAttribute('src') ?? '';
		if (!isLocalImage(src)) node.removeAttribute('src');
		node.setAttribute('loading', 'lazy');
	}
	if (node.tagName === 'INPUT') node.setAttribute('disabled', '');
});

const sanitizeOptions = {
	FORBID_TAGS: [
		'style',
		'form',
		'iframe',
		'object',
		'embed',
		'link',
		'meta',
		'base',
		'textarea',
		'select'
	],
	FORBID_ATTR: ['style', 'srcset', 'action', 'formaction'],
	ADD_ATTR: ['target']
};

/** Sanitizes HTML from a model or a user: no scripts, handlers, styles, frames or remote images. */
export function sanitize(html: string): string {
	return purify.sanitize(html, sanitizeOptions);
}

/** Renders one markdown block to sanitized HTML. */
export function renderMarkdown(src: string): string {
	return sanitize(marked.parse(src, { async: false }));
}

/** Sanitizes an SVG (mermaid output). */
export function sanitizeSvg(svg: string): string {
	return purify.sanitize(svg, {
		USE_PROFILES: { svg: true, svgFilters: true },
		FORBID_TAGS: ['foreignObject']
	});
}
