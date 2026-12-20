import { isElementNode, type ParseResult } from '@openuidev/lang-core';
import { OPENUI_LIMITS } from './limits.ts';

// The renderer's side of the limits of spec 27 §4.4. The server's validator checks the same before a final answer
// is accepted; here they protect the page from programs that were never validated (intermediate messages).

export type LimitProblem = 'size' | 'statements' | 'depth' | 'nodes';

export function programBytes(source: string): number {
	return new TextEncoder().encode(source).length;
}

/** The first limit a parsed program breaks, or null. Counts the element tree before `@Each` expands it. */
export function parsedLimitProblem(result: ParseResult | null): LimitProblem | null {
	if (!result) return null;
	if (result.meta.statementCount > OPENUI_LIMITS.statements) return 'statements';
	let nodes = 0;
	let problem: LimitProblem | null = null;
	const seen = new Set<unknown>();
	const walk = (value: unknown, depth: number): void => {
		if (problem || value === null || typeof value !== 'object' || seen.has(value)) return;
		seen.add(value);
		if (isElementNode(value)) {
			if (++nodes > OPENUI_LIMITS.renderedNodes) problem = 'nodes';
			else if (depth > OPENUI_LIMITS.depth) problem = 'depth';
			else for (const prop of Object.values(value.props)) walk(prop, depth + 1);
		} else if (Array.isArray(value)) for (const item of value) walk(item, depth);
		else for (const item of Object.values(value)) walk(item, depth);
	};
	walk(result.root, 1);
	return problem;
}

/** Rendered components in the DOM (after `@Each`), checked once the program has rendered. */
export function renderedNodes(element: HTMLElement): number {
	return element.querySelectorAll('[data-ou]').length;
}
