/**
 * Compatibility of two library specs within one library version (spec 27 §4.3, D75): the new one may only add
 * components, functions, actions, query tools, enum values and optional arguments at the end.
 */

type Json = null | boolean | number | string | Json[] | { [key: string]: Json };
type JsonObject = { [key: string]: Json };

export interface LibrarySpecFile {
	id: string;
	version: number;
	langVersion: string;
	root: string;
	components: Record<string, { signature: string; description?: string }>;
	functions?: Record<string, { signature: string; description?: string }>;
	actions?: Record<string, { signature: string; description?: string }>;
	tools?: { name: string }[];
	schema: JsonObject;
}

const isObject = (v: Json | undefined): v is JsonObject =>
	typeof v === 'object' && v !== null && !Array.isArray(v);

/** True when every value the old schema accepts, the new one accepts too, as far as these specs use JSON Schema. */
type Defs = JsonObject;

/** Follows `#/$defs/<name>` references, so a type moved into $defs compares equal to the inline one. */
function deref(schema: Json | undefined, defs: Defs, depth = 0): Json | undefined {
	if (!isObject(schema) || typeof schema.$ref !== 'string' || depth > 8) return schema;
	const name = schema.$ref.startsWith('#/$defs/') ? schema.$ref.slice('#/$defs/'.length) : null;
	const target = name === null ? undefined : defs[name];
	if (target === undefined) return schema;
	const { $ref: _ref, ...rest } = schema;
	void _ref;
	return deref(isObject(target) ? { ...target, ...rest } : target, defs, depth + 1);
}

function widens(
	oldInput: Json | undefined,
	newInput: Json | undefined,
	oldDefs: Defs = {},
	newDefs: Defs = {}
): boolean {
	const oldSchema = deref(oldInput, oldDefs);
	const newSchema = deref(newInput, newDefs);
	if (JSON.stringify(oldSchema) === JSON.stringify(newSchema)) return true;
	if (!isObject(oldSchema) || !isObject(newSchema)) return false;
	const keys = new Set([...Object.keys(oldSchema), ...Object.keys(newSchema)]);
	for (const key of keys) {
		const a = oldSchema[key];
		const b = newSchema[key];
		if (key === 'enum') {
			if (!Array.isArray(a) || !Array.isArray(b)) return false;
			const values = new Set(b.map((v) => JSON.stringify(v)));
			if (!a.every((v) => values.has(JSON.stringify(v)))) return false;
		} else if (key === 'description') {
			continue;
		} else if (key === 'properties') {
			if (!isObject(a) || !isObject(b)) return false;
			for (const [name, prop] of Object.entries(a))
				if (!widens(prop, b[name], oldDefs, newDefs)) return false;
		} else if (key === 'required') {
			const before = new Set(Array.isArray(a) ? a.map((v) => JSON.stringify(v)) : []);
			if (Array.isArray(b) && b.some((name) => !before.has(JSON.stringify(name)))) return false;
		} else if (!widens(a, b, oldDefs, newDefs)) {
			return false;
		}
	}
	return true;
}

/** The problems that make `next` incompatible with `previous`; empty when compatible or the version was raised. */
export function compatibilityProblems(previous: LibrarySpecFile, next: LibrarySpecFile): string[] {
	if (next.version > previous.version || next.id !== previous.id) return [];
	const problems: string[] = [];
	const oldDefs = (previous.schema.$defs ?? {}) as JsonObject;
	const newDefs = (next.schema.$defs ?? {}) as JsonObject;
	for (const name of Object.keys(previous.components)) {
		if (!next.components[name]) {
			problems.push(`component ${name} was removed`);
			continue;
		}
		const oldDef = oldDefs[name];
		const newDef = newDefs[name];
		if (!isObject(oldDef) || !isObject(newDef)) continue;
		const oldProps = Object.keys((oldDef.properties ?? {}) as JsonObject);
		const newProps = Object.keys((newDef.properties ?? {}) as JsonObject);
		if (oldProps.some((p, i) => newProps[i] !== p)) {
			problems.push(
				`${name}: arguments were removed or reordered (${oldProps.join(', ')} → ${newProps.join(', ')})`
			);
			continue;
		}
		const added = newProps.slice(oldProps.length);
		const newRequired = new Set(Array.isArray(newDef.required) ? newDef.required.map(String) : []);
		for (const p of added)
			if (newRequired.has(p)) problems.push(`${name}: new argument ${p} is required`);
		const { properties: oldProperties, ...oldRest } = oldDef;
		const { properties: newProperties, ...newRest } = newDef;
		// A new argument's own requiredness is reported above
		if (Array.isArray(newRest.required))
			newRest.required = newRest.required.filter(
				(p) => typeof p === 'string' && oldProps.includes(p)
			);
		const newPropsObj = newProperties as JsonObject;
		const kept: JsonObject = Object.fromEntries(oldProps.map((p) => [p, newPropsObj[p] ?? null]));
		if (
			!widens(
				{ ...oldRest, properties: oldProperties ?? {} },
				{ ...newRest, properties: kept },
				oldDefs,
				newDefs
			)
		) {
			problems.push(`${name}: an argument's type was narrowed or became required`);
		}
	}
	for (const name of Object.keys(previous.functions ?? {}))
		if (!next.functions?.[name]) problems.push(`function @${name} was removed`);
	for (const name of Object.keys(previous.actions ?? {}))
		if (!next.actions?.[name]) problems.push(`action @${name} was removed`);
	const tools = new Set((next.tools ?? []).map((t) => t.name));
	for (const tool of previous.tools ?? [])
		if (!tools.has(tool.name)) problems.push(`query tool ${tool.name} was removed`);
	if (previous.root !== next.root)
		problems.push(`the root changed from ${previous.root} to ${next.root}`);
	return problems;
}
