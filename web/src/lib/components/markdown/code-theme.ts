// The appearance preference's code theme (spec 20 §4.1); `github` follows the light or dark theme. Kept apart from
// the highlighter so state code can set it without loading the markdown renderer.

let codeTheme = 'github';

export function setCodeTheme(theme: string): void {
	codeTheme = theme;
}

export function getCodeTheme(): string {
	return codeTheme;
}
