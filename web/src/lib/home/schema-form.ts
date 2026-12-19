// The block settings dialog's fields, generated from a block's option schema (spec 26 §6.4). Only what the built-in
// blocks and script blocks use gets its own control; any other option is edited as JSON. The server validates the
// result when the draft is validated or saved.

export type FieldKind = 'text' | 'number' | 'boolean' | 'select' | 'multi' | 'list' | 'json';

export interface Field {
	name: string;
	label: string;
	description?: string;
	kind: FieldKind;
	/** Choices of `select` and `multi`. */
	choices?: string[];
	min?: number;
	max?: number;
	integer?: boolean;
	default?: unknown;
}

type Schema = Record<string, unknown>;

const asSchema = (value: unknown): Schema =>
	value && typeof value === 'object' && !Array.isArray(value) ? (value as Schema) : {};

/** Follows a local `$ref` (`#/$defs/name`) of the root schema. */
function deref(schema: Schema, root: Schema): Schema {
	let current = schema;
	for (let depth = 0; depth < 5 && typeof current.$ref === 'string'; depth++) {
		const match = /^#\/\$defs\/([^/]+)$/.exec(current.$ref);
		if (!match) break;
		const rest = { ...current };
		delete rest.$ref;
		current = { ...asSchema(asSchema(root.$defs)[match[1]]), ...rest };
	}
	return current;
}

const humanize = (name: string) =>
	name.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/^./, (c) => c.toUpperCase());

const stringChoices = (value: unknown): string[] | undefined =>
	Array.isArray(value) && value.every((v) => typeof v === 'string') ? value : undefined;

/** The fields of an object schema's properties, in their order. */
export function fieldsOf(schemaValue: unknown): Field[] {
	const root = asSchema(schemaValue);
	const properties = asSchema(root.properties);
	return Object.entries(properties).map(([name, value]) => {
		const schema = deref(asSchema(value), root);
		const field: Field = {
			name,
			label: typeof schema.title === 'string' ? schema.title : humanize(name),
			description: typeof schema.description === 'string' ? schema.description : undefined,
			kind: 'json',
			default: schema.default
		};
		const choices = stringChoices(schema.enum);
		if (choices) return { ...field, kind: 'select', choices };
		switch (schema.type) {
			case 'string':
				return { ...field, kind: 'text' };
			case 'integer':
			case 'number':
				return {
					...field,
					kind: 'number',
					integer: schema.type === 'integer',
					min: typeof schema.minimum === 'number' ? schema.minimum : undefined,
					max: typeof schema.maximum === 'number' ? schema.maximum : undefined
				};
			case 'boolean':
				return { ...field, kind: 'boolean' };
			case 'array': {
				const items = deref(asSchema(schema.items), root);
				const itemChoices = stringChoices(items.enum);
				if (itemChoices) return { ...field, kind: 'multi', choices: itemChoices };
				if (items.type === 'string') return { ...field, kind: 'list' };
				return field;
			}
			default:
				return field;
		}
	});
}

/** The text a field shows for a value. */
export function fieldText(field: Field, value: unknown): string {
	if (value === undefined || value === null) return '';
	if (field.kind === 'list' && Array.isArray(value)) return value.join(', ');
	if (typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean') {
		return field.kind === 'json' ? JSON.stringify(value) : String(value);
	}
	return JSON.stringify(value, null, 2);
}

/**
 * Reads a field's input back into an option value; `undefined` leaves the option out (the block's default).
 * Throws for JSON that does not parse.
 */
export function fieldValue(field: Field, text: string): unknown {
	const trimmed = text.trim();
	if (trimmed === '') return undefined;
	switch (field.kind) {
		case 'number': {
			const number = Number(trimmed);
			if (!Number.isFinite(number)) return undefined;
			return field.integer ? Math.round(number) : number;
		}
		case 'list':
			return trimmed
				.split(',')
				.map((item) => item.trim())
				.filter(Boolean);
		case 'json':
			return JSON.parse(trimmed) as unknown;
		default:
			return trimmed;
	}
}
