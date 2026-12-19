// The client's half of spec 26 §8.1 for `style` attributes in templates. The server sanitizes the template source
// (`HomeCss.SanitizeDeclarations`); values bound from home data only exist in the browser, so the rendered attribute
// is sanitized again here with the same rules: no URLs other than the pack's assets, no `expression()`, `src()`,
// `element()` or `paint()`, no escapes outside strings, no `javascript:`, no `behavior`/`-moz-binding`, no rules.

const forbiddenProperties = new Set(['behavior', '-ms-behavior', '-moz-binding']);
const forbiddenFunctions = new Set(['expression', 'src', 'element', '-moz-element', 'paint']);
const imageSetFunctions = new Set(['image-set', '-webkit-image-set']);
const animationKeywords = new Set([
	'none',
	'infinite',
	'linear',
	'ease',
	'ease-in',
	'ease-out',
	'ease-in-out',
	'step-start',
	'step-end',
	'alternate',
	'alternate-reverse',
	'normal',
	'reverse',
	'forwards',
	'backwards',
	'both',
	'running',
	'paused',
	'initial',
	'inherit',
	'unset',
	'revert',
	'revert-layer',
	'auto',
	'replace',
	'add',
	'accumulate'
]);

/** Keyframes of a design are renamed `home-<name>` (§8.1). */
export const keyframePrefix = 'home-';

type Token =
	| { kind: 'string'; text: string; value: string }
	| { kind: 'function'; text: string; name: string }
	| { kind: 'ident'; text: string }
	| { kind: 'open' | 'close' | 'comma' | 'space' | 'other'; text: string };

function tokenize(value: string): Token[] | null {
	const tokens: Token[] = [];
	let i = 0;
	while (i < value.length) {
		const ch = value[i];
		if (ch === '"' || ch === "'") {
			let j = i + 1;
			while (j < value.length && value[j] !== ch) {
				if (value[j] === '\\') j++;
				j++;
			}
			const text = value.slice(i, j + 1);
			tokens.push({ kind: 'string', text, value: value.slice(i + 1, j) });
			i = j + 1;
		} else if (ch === '\\') {
			return null;
		} else if (
			/\d/.test(ch) ||
			((ch === '.' || ch === '-' || ch === '+') && /\d/.test(value[i + 1] ?? ''))
		) {
			// A number or dimension (`1.5s`, `-2px`, `50%`).
			let j = i + 1;
			while (j < value.length && /[\d.]/.test(value[j])) j++;
			while (j < value.length && /[\w%-]/.test(value[j])) j++;
			tokens.push({ kind: 'other', text: value.slice(i, j) });
			i = j;
		} else if (ch === '#') {
			let j = i + 1;
			while (j < value.length && /[\w-]/.test(value[j])) j++;
			tokens.push({ kind: 'other', text: value.slice(i, j) });
			i = j;
		} else if (/[\w-]/.test(ch)) {
			let j = i;
			while (j < value.length && /[\w-]/.test(value[j])) j++;
			const name = value.slice(i, j);
			if (value[j] === '(') {
				tokens.push({ kind: 'function', text: value.slice(i, j + 1), name: name.toLowerCase() });
				j++;
			} else tokens.push({ kind: 'ident', text: name });
			i = j;
		} else if (/\s/.test(ch)) {
			let j = i;
			while (j < value.length && /\s/.test(value[j])) j++;
			tokens.push({ kind: 'space', text: value.slice(i, j) });
			i = j;
		} else {
			tokens.push({
				kind: ch === '(' ? 'open' : ch === ')' ? 'close' : ch === ',' ? 'comma' : 'other',
				text: ch
			});
			i++;
		}
	}
	return tokens;
}

function isAsset(value: string): boolean {
	const v = value.trim();
	return (
		v.startsWith('asset:assets/') && !v.includes('\\') && !v.includes('..') && !/[\s"'()]/.test(v)
	);
}

/** Splits declarations at `;` outside strings and parentheses. */
function declarations(style: string): string[] {
	const out: string[] = [];
	let depth = 0;
	let quote: string | null = null;
	let start = 0;
	for (let i = 0; i < style.length; i++) {
		const ch = style[i];
		if (quote) {
			if (ch === '\\') i++;
			else if (ch === quote) quote = null;
		} else if (ch === '"' || ch === "'") quote = ch;
		else if (ch === '(') depth++;
		else if (ch === ')') depth = Math.max(0, depth - 1);
		else if (ch === ';' && depth === 0) {
			out.push(style.slice(start, i));
			start = i + 1;
		}
	}
	out.push(style.slice(start));
	return out;
}

/**
 * Sanitizes the value of a `style` attribute. `asset` maps a pack path (`assets/…`) to its URL, or gives undefined
 * for a file the pack does not have.
 */
export function sanitizeStyle(style: string, asset: (path: string) => string | undefined): string {
	const kept: string[] = [];
	for (const declaration of declarations(style.replace(/\/\*[\s\S]*?\*\//g, ''))) {
		const colon = declaration.indexOf(':');
		if (colon < 0) continue;
		const name = declaration.slice(0, colon).trim();
		const raw = declaration.slice(colon + 1).trim();
		if (
			!/^-{0,2}[a-zA-Z_][\w-]*$/.test(name) ||
			forbiddenProperties.has(name.toLowerCase()) ||
			!raw
		)
			continue;
		if (/[{}<>@]/.test(raw.replace(/(["'])(?:\\.|(?!\1).)*\1/g, '""'))) continue;
		if (/javascript:/i.test(raw)) continue;
		const value = rewrite(raw, name.toLowerCase(), asset);
		if (value !== null) kept.push(`${name}: ${value}`);
	}
	return kept.join('; ');
}

function rewrite(
	raw: string,
	property: string,
	asset: (path: string) => string | undefined
): string | null {
	// An unquoted url(…) is one token.
	const unquoted = raw.replace(/url\(\s*([^"'()\s]+)\s*\)/gi, (_, url: string) => `url("${url}")`);
	const tokens = tokenize(unquoted);
	if (!tokens) return null;
	const animation = property === 'animation' || property === 'animation-name';
	let depth = 0;
	const stack: string[] = [];
	let out = '';
	for (let k = 0; k < tokens.length; k++) {
		const token = tokens[k];
		switch (token.kind) {
			case 'function': {
				if (forbiddenFunctions.has(token.name) || token.name === 'image') return null;
				if (token.name === 'var' && stack.some((f) => imageSetFunctions.has(f))) return null;
				if (token.name === 'url') {
					const inner = tokens.slice(k + 1).find((t) => t.kind !== 'space');
					if (inner?.kind !== 'string' || !isAsset(inner.value)) return null;
				}
				depth++;
				stack.push(token.name);
				out += token.text;
				continue;
			}
			case 'open':
				depth++;
				stack.push('');
				break;
			case 'close':
				depth = Math.max(0, depth - 1);
				stack.pop();
				break;
			case 'string': {
				if (/javascript:/i.test(token.value)) return null;
				const inImageSet = stack.some((f) => imageSetFunctions.has(f));
				if (stack.at(-1) === 'url' || inImageSet) {
					if (!isAsset(token.value)) return null;
					const url = asset(token.value.trim().slice('asset:'.length));
					if (!url) return null;
					out += JSON.stringify(url);
					continue;
				}
				break;
			}
			case 'ident':
				if (
					animation &&
					depth === 0 &&
					!animationKeywords.has(token.text.toLowerCase()) &&
					!token.text.startsWith('-')
				) {
					out += keyframePrefix + token.text;
					continue;
				}
				break;
		}
		out += token.text;
	}
	return out.trim();
}
