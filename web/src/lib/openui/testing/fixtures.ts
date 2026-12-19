import {
	createStore,
	evaluate,
	evaluateRoot,
	markReactive,
	type EvaluationContext,
	type LibraryJSONSchema,
	type OpenUIError,
	type ParseResult
} from '@openuidev/lang-core';
import { createLibrary, defineAction, defineComponent, type Library } from '@openuidev/svelte-lang';
import { z } from 'zod/v4';
import FixtureButton from './FixtureButton.svelte';
import FixtureForm from './FixtureForm.svelte';
import FixtureInput from './FixtureInput.svelte';
import FixtureNode from './FixtureNode.svelte';

// The OpenUI Lang 1.0 conformance fixtures (tests/fixtures/openui, spec 27 §5.3) for the OpenUiBlock tests: the
// test library of library.json with test renderers, and the summary and comparison rules of the fixtures' README,
// as upstream's harness (lang-core src/__tests__/conformance.test.ts) applies them.

type Dict = Record<string, unknown>;
type Params = { properties?: Dict };

const files = import.meta.glob<string>('../../../../../tests/fixtures/openui/1.0/**/*.{json,oui}', {
	query: '?raw',
	import: 'default',
	eager: true
});
const prefix = '../../../../../tests/fixtures/openui/1.0/';

export function fixtureFile(path: string): string | undefined {
	return files[prefix + path];
}

/** The case folders of an area, sorted. */
export function fixtureCases(area: string): string[] {
	const names = new Set<string>();
	for (const key of Object.keys(files)) {
		const rest = key.slice(prefix.length).split('/');
		if (rest[0] === area && rest.length === 3) names.add(rest[1]);
	}
	return [...names].sort();
}

const spec = JSON.parse(fixtureFile('library.json')!) as {
	root: string;
	schema: LibraryJSONSchema & {
		$defs: Record<string, Params>;
		functions?: Record<string, { description?: string; params: Params }>;
		actions?: Record<string, { params: Params }>;
	};
	components: Record<string, { signature: string; description: string }>;
};

const renderers: Record<string, unknown> = {
	Form: FixtureForm,
	Input: FixtureInput,
	Button: FixtureButton
};

function shape({ properties = {} }: Params, bindable = new Set<string>()) {
	return z.object(
		Object.fromEntries(
			Object.keys(properties).map((key) => {
				const s = z.any();
				if (bindable.has(key)) markReactive(s);
				return [key, s];
			})
		)
	);
}

const upper = ({ text }: { text?: unknown }) =>
	(typeof text === 'string' ? text : '').toUpperCase();

/** library.json as a svelte-lang library, parsed with its schema as it is. */
export const fixtureLibrary = {
	...createLibrary({
		components: Object.entries(spec.components).map(([name, { signature, description }]) =>
			defineComponent({
				name,
				description,
				props: shape(
					spec.schema.$defs[name],
					new Set([...signature.matchAll(/(\w+)\??: \$binding</g)].map((m) => m[1]))
				),
				component: (renderers[name] ?? FixtureNode) as never
			})
		),
		functions: Object.entries(spec.schema.functions ?? {}).map(([name, f]) => ({
			name,
			description: f.description ?? '',
			params: shape(f.params),
			fn: upper
		})) as never,
		actions: Object.entries(spec.schema.actions ?? {}).map(([name, a]) =>
			defineAction({ name, description: '', params: shape(a.params) })
		) as never,
		root: spec.root
	}),
	toJSONSchema: () => spec.schema
} as unknown as Library;

const json = <T>(v: T): T => (v === undefined ? v : (JSON.parse(JSON.stringify(v)) as T));
export const same = (a: unknown, b: unknown) =>
	JSON.stringify(canonical(json(a) ?? null)) === JSON.stringify(canonical(json(b) ?? null));

function canonical(v: unknown): unknown {
	if (Array.isArray(v)) return v.map(canonical);
	if (v && typeof v === 'object')
		return Object.fromEntries(
			Object.keys(v)
				.sort()
				.map((k) => [k, canonical((v as Dict)[k])])
		);
	return v;
}

const actionParams = Object.fromEntries(
	Object.entries(spec.schema.actions ?? {}).map(([name, a]) => [
		name,
		Object.keys(a.params.properties ?? {})
	])
);

type Ev = (ast: unknown) => unknown;

function summarizeAction(s: Dict, ev: Ev): Dict {
	switch (s.type) {
		case 'continue_conversation':
			return {
				action: 'ToAssistant',
				args: s.context == null ? [s.message] : [s.message, s.context]
			};
		case 'open_url':
			return { action: 'OpenUrl', args: [s.url] };
		case 'set':
			return { action: 'Set', args: [s.target, ev(s.valueAST) ?? null] };
		case 'reset':
			return { action: 'Reset', args: s.targets };
		case 'run':
			return { action: 'Run', args: [s.statementId] };
		default: {
			const params = (s.params as Dict | undefined) ?? {};
			const keys = actionParams[s.name as string] ?? Object.keys(params);
			return { action: s.name, args: keys.map((k) => summarize(params[k], ev)) };
		}
	}
}

function summarize(v: unknown, ev: Ev): unknown {
	if (v == null || typeof v !== 'object') return v ?? null;
	if (Array.isArray(v)) return v.map((x) => summarize(x, ev));
	const o = v as Dict;
	if (o.type === 'element') {
		const props = Object.entries(o.props as Dict)
			.map(([k, pv]) => [k, summarize(pv, ev)] as const)
			.filter(([, s]) => s !== null);
		return { type: o.typeName, props: Object.fromEntries(props) };
	}
	if (Array.isArray(o.steps))
		return { actions: (o.steps as Dict[]).map((s) => summarizeAction(s, ev)) };
	if (o.__reactive === 'assign') return { $binding: o.target };
	return Object.fromEntries(Object.entries(o).map(([k, pv]) => [k, summarize(pv, ev)]));
}

/** The canonical result at stream end (README, "How the tree is summarized"), from what OpenUiBlock reported. */
export function canonicalResult(result: ParseResult, errors: OpenUIError[]): Dict {
	const store = createStore();
	store.initialize(result.stateDeclarations, {});
	const functions = Object.fromEntries(
		Object.entries(spec.schema.functions ?? {}).map(([name, f]) => [name, { ...f, fn: upper }])
	);
	const ctx: EvaluationContext = {
		getState: (name) => store.get(name) ?? null,
		resolveRef: (name) => {
			const q = result.queryStatements.find((s) => s.statementId === name);
			if (q) return q.defaultsAST ? evaluate(q.defaultsAST, ctx) : null;
			const m = result.mutationStatements.some((s) => s.statementId === name);
			return m ? { status: 'idle', data: null, error: null } : null;
		},
		functions: functions,
		actions: spec.schema.actions
	};
	const tree = evaluateRoot(result, { ctx, library: fixtureLibrary as never, store, errors: [] });
	return {
		root: summarize(tree, (ast) => evaluate(ast as never, ctx)),
		errors: errors.map(({ code, statementId }) => ({ code, statementId })),
		unresolved: result.meta.unresolved,
		orphans: result.meta.orphaned,
		incomplete: result.meta.incomplete,
		state: json(result.stateDeclarations)
	};
}

function claims(expected: Dict[], actual: Dict[]): boolean {
	const pool = [...actual];
	return [...expected]
		.sort((a, b) => Object.keys(b).length - Object.keys(a).length)
		.every((e) => {
			const i = pool.findIndex((a) => Object.entries(e).every(([k, v]) => same(v, a[k] ?? null)));
			return i !== -1 && pool.splice(i, 1).length === 1;
		});
}

const asSet = (xs: unknown) => (Array.isArray(xs) ? [...new Set(xs.map(String))].sort() : xs);

const compare: Record<string, (want: unknown, got: unknown) => boolean> = {
	root: same,
	errors: (w, g) =>
		(w as Dict[]).length === (g as Dict[]).length && claims(w as Dict[], g as Dict[]),
	unresolved: (w, g) => same(asSet(w), asSet(g)),
	orphans: (w, g) => same(asSet(w), asSet(g)),
	incomplete: same,
	state: same
};

/** The differences between `expected.json` and a result; empty when the case passes. */
export function differences(expected: Dict, actual: Dict): string[] {
	return Object.entries(compare)
		.filter(([k, ok]) => (k in expected || k !== 'state') && !ok(expected[k], actual[k]))
		.map(
			([k]) => `${k}: expected ${JSON.stringify(expected[k])}, got ${JSON.stringify(actual[k])}`
		);
}
