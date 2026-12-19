import { Liquid, type Template } from 'liquidjs';
import { homeScopes, type HomeData, type HomeScope } from '#lib/api/home.ts';

// Template designs (spec 26 §5.5): Liquid rendered by liquidjs with the tags and filters of `homeApi` 1. The server
// checks templates with Fluid configured the same way (`HomeTemplate`); the conformance fixtures in
// `tests/fixtures/home-templates/` keep the two engines' output the same.

/** The Liquid tags of `homeApi` 1, with their end tags (the server's `HomeCatalog.Tags`). */
export const templateTags = [
	'assign',
	'break',
	'capture',
	'case',
	'comment',
	'continue',
	'else',
	'elsif',
	'endcapture',
	'endcase',
	'endcomment',
	'endfor',
	'endif',
	'endraw',
	'endunless',
	'for',
	'if',
	'raw',
	'unless',
	'when'
] as const;

/** The standard filters both engines have (the server's `HomeCatalog.StandardFilters`). */
export const standardFilters = [
	'abs',
	'append',
	'at_least',
	'at_most',
	'capitalize',
	'ceil',
	'compact',
	'concat',
	'date',
	'default',
	'divided_by',
	'downcase',
	'escape',
	'escape_once',
	'first',
	'floor',
	'join',
	'last',
	'lstrip',
	'map',
	'minus',
	'modulo',
	'newline_to_br',
	'plus',
	'prepend',
	'remove',
	'remove_first',
	'replace',
	'replace_first',
	'reverse',
	'round',
	'rstrip',
	'size',
	'slice',
	'sort',
	'sort_natural',
	'split',
	'strip',
	'strip_html',
	'strip_newlines',
	'times',
	'truncate',
	'truncatewords',
	'uniq',
	'upcase',
	'url_decode',
	'url_encode',
	'where'
] as const;

/** otomo's own filters. */
export const otomoFilters = [
	'relative_time',
	'duration',
	'status_label',
	'number_short',
	'money',
	'agent'
] as const;

/** What the locale-dependent filters use; tests pass fixed ones. */
export interface TemplateFormat {
	relativeTime(iso: string): string;
	statusLabel(status: string): string;
}

/** An error in a template, with what Liquid says about where. */
export class TemplateError extends Error {}

const fixed = (n: number, digits: number) => String(Number(n.toFixed(digits)));

/** `h:mm:ss` from an hour on, else `m:ss` (the server's stand-in is the same). */
export function duration(input: unknown): string {
	const seconds = Math.max(0, Math.floor(Number(input) || 0));
	const h = Math.floor(seconds / 3600);
	const m = Math.floor((seconds % 3600) / 60);
	const s = String(seconds % 60).padStart(2, '0');
	return h ? `${h}:${String(m).padStart(2, '0')}:${s}` : `${m}:${s}`;
}

/** 1234 → `1.2k`, 2500000 → `2.5M`. */
export function numberShort(input: unknown): string {
	const n = Number(input) || 0;
	const abs = Math.abs(n);
	if (abs >= 1_000_000) return `${fixed(n / 1_000_000, 1)}M`;
	if (abs >= 1_000) return `${fixed(n / 1_000, 1)}k`;
	return fixed(n, 2);
}

/** `0.42 USD`: the same text in every locale, so that the server checks what the page shows. */
export function money(input: unknown, currency: unknown = 'USD'): string {
	return `${(Number(input) || 0).toFixed(2)} ${typeof currency === 'string' && currency ? currency : 'USD'}`;
}

/** A Liquid engine with the tags and filters of `homeApi` 1. */
export function createTemplateEngine(format: TemplateFormat): Liquid {
	const engine = new Liquid({
		outputEscape: 'escape',
		strictFilters: true,
		strictVariables: false,
		ownPropertyOnly: true,
		cache: false
	});
	// Tags outside `homeApi` 1 fail to parse; the server reports them as `liquid_tag`.
	const allowedTags = new Set<string>(templateTags);
	for (const name of Object.keys(engine.tags)) {
		if (allowedTags.has(name)) continue;
		engine.registerTag(name, {
			parse(token) {
				throw new TemplateError(
					`The Liquid tag '${name}' is not available in home templates (${token.getText()}).`
				);
			},
			render() {}
		});
	}
	// Filters outside the catalog are unknown, so strict filters refuse them.
	const allowedFilters = new Set<string>([...standardFilters, ...otomoFilters]);
	for (const name of Object.keys(engine.filters))
		if (!allowedFilters.has(name)) engine.unregisterFilter(name);

	// Every output is escaped already; like Fluid, `escape` must not escape it twice.
	const text = (input: unknown) =>
		typeof input === 'string' || typeof input === 'number' ? String(input) : '';
	engine.registerFilter('escape', text);
	engine.registerFilter('escape_once', text);
	engine.registerFilter('relative_time', (input: unknown) =>
		typeof input === 'string' && input ? format.relativeTime(input) : ''
	);
	engine.registerFilter('duration', duration);
	engine.registerFilter('status_label', (input: unknown) =>
		format.statusLabel(typeof input === 'string' ? input : '')
	);
	engine.registerFilter('number_short', numberShort);
	engine.registerFilter('money', money);
	engine.registerFilter(
		'agent',
		function (this: { context: { getSync(path: string[]): unknown } }, input: unknown) {
			const agents = this.context.getSync(['agents']);
			if (!Array.isArray(agents) || typeof input !== 'string') return null;
			return (
				(agents as { id: string; slug: string }[]).find(
					(a) => a.id === input || a.slug === input || `@${a.slug}` === input
				) ?? null
			);
		}
	);
	return engine;
}

/** A parsed template with the home data scopes it reads. */
export interface ParsedTemplate {
	templates: Template[];
	scopes: HomeScope[];
}

/** Parses a template; a syntax error or a tag outside `homeApi` 1 is a `TemplateError`. */
export function parseTemplate(engine: Liquid, source: string): ParsedTemplate {
	let templates: Template[];
	try {
		templates = engine.parse(source);
	} catch (error) {
		throw new TemplateError(error instanceof Error ? error.message : String(error));
	}
	const names = new Set(
		engine.globalVariableSegmentsSync(templates).map((segments) => String(segments[0]))
	);
	// The `agent` filter looks agents up.
	if (/\|\s*agent\b/.test(source)) names.add('agents');
	return { templates, scopes: homeScopes.filter((scope) => names.has(scope)) };
}

/** Renders a parsed template with the home data and the design's options. */
export function renderTemplate(
	engine: Liquid,
	template: ParsedTemplate,
	data: HomeData,
	options: Record<string, unknown> = {}
): string {
	try {
		return engine.renderSync(template.templates, { ...data, options }) as string;
	} catch (error) {
		throw new TemplateError(error instanceof Error ? error.message : String(error));
	}
}
