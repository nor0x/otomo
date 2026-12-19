// Theme tokens of homeApi 1 (spec 26 §4.3): the SPA's theme variables of `src/routes/layout.css` without `--`, plus
// `font-body`, `font-heading`, `font-mono` and `shadow`. The server's `Home/Catalog/tokens.json` is the source;
// `tokens.spec.ts` checks that this list matches it.

export type TokenKind = 'color' | 'length' | 'font' | 'shadow';

const colors = [
	'background',
	'foreground',
	'muted',
	'muted-foreground',
	'surface',
	'surface-foreground',
	'border',
	'input',
	'ring',
	'primary',
	'primary-foreground',
	'accent',
	'accent-foreground',
	'destructive',
	'destructive-foreground',
	'status-ok',
	'status-running',
	'status-waiting',
	'status-error',
	'status-idle',
	'status-offline',
	'risk-low',
	'risk-medium',
	'risk-high',
	'chart-1',
	'chart-2',
	'chart-3',
	'chart-4',
	'chart-5',
	'chart-6',
	'chart-7',
	'chart-8',
	'chart-grid',
	'chart-other'
] as const;

export const tokens: Readonly<Record<string, TokenKind>> = {
	...Object.fromEntries(colors.map((name) => [name, 'color' as const])),
	radius: 'length',
	'font-body': 'font',
	'font-heading': 'font',
	'font-mono': 'font',
	shadow: 'shadow'
};

/** The built-in font names a theme may use, and the stacks they stand for. */
export const fontStacks: Readonly<Record<string, string>> = {
	'system-sans':
		"ui-sans-serif, system-ui, -apple-system, 'Segoe UI', Roboto, 'Helvetica Neue', Arial, sans-serif",
	'system-serif': "ui-serif, Georgia, Cambria, 'Times New Roman', Times, serif",
	'system-mono':
		"ui-monospace, 'SF Mono', 'Cascadia Code', 'JetBrains Mono', Menlo, Consolas, monospace",
	inter: "Inter, ui-sans-serif, system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif",
	'jetbrains-mono': "'JetBrains Mono', ui-monospace, 'SF Mono', Menlo, Consolas, monospace"
};

/** Fonts that the surface sets as `--home-font-*` (the app's `font-sans` and `font-mono` utilities are fixed stacks). */
const fontVariables: Readonly<Record<string, string>> = {
	'font-body': '--home-font-body',
	'font-heading': '--home-font-heading',
	'font-mono': '--home-font-mono'
};

/** A font token's value as a `font-family` list: a built-in name's stack, or a pack font's family with a fallback. */
export function fontFamily(value: string, fallback: string = fontStacks['system-sans']): string {
	return fontStacks[value] ?? `"${value.replace(/["\\]/g, '')}", ${fallback}`;
}

/**
 * The CSS custom properties for a theme's tokens. Unknown names are skipped (the server keeps only known ones); colors,
 * lengths and shadows become `--<name>`, fonts `--home-font-*`, and `shadow` `--home-shadow`.
 */
export function tokenProperties(
	values: Readonly<Record<string, string>> | null | undefined
): [string, string][] {
	const result: [string, string][] = [];
	for (const [name, value] of Object.entries(values ?? {})) {
		const kind = tokens[name];
		if (!kind) continue;
		if (kind === 'font') {
			const fallback = name === 'font-mono' ? fontStacks['system-mono'] : fontStacks['system-sans'];
			result.push([fontVariables[name], fontFamily(value, fallback)]);
		} else if (kind === 'shadow') {
			result.push(['--home-shadow', value]);
		} else {
			result.push([`--${name}`, value]);
		}
	}
	return result;
}
