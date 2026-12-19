/**
 * The otomo component library for OpenUI Lang (spec 27 §4.3, D75): schemas, descriptions, functions, actions and
 * query tools. Nothing here imports Svelte, so `scripts/gen-openui.ts` can load it in Node to generate the library
 * spec and the prompt section; `index.ts` binds each definition to its Svelte component.
 *
 * Versioning (D75): within LIBRARY_VERSION only add components, functions, actions, query tools, enum values and
 * optional arguments at the end of a component's list. Anything else raises LIBRARY_VERSION; the generator refuses
 * an incompatible change otherwise.
 */
import { z } from 'zod/v4';
import {
	action,
	defineAction,
	defineFunction,
	tagSchemaId,
	type SubComponentOf,
	type ToolSpec
} from '@openuidev/lang-core';
import { reactive } from '@openuidev/lang-core/runtime';
import { formatValue, valueFormats } from '../format.ts';

export const LIBRARY_ID = 'otomo';
export const LIBRARY_VERSION = 1;
/** The OpenUI Lang version otomo implements and checks against the upstream fixtures (D76). */
export const LANG_VERSION = '1.0';
export const ROOT_COMPONENT = 'Stack';

export interface ComponentDefinition {
	name: string;
	description: string;
	props: z.ZodObject;
}

const tone = z.enum(['info', 'success', 'warning', 'danger']);
const format = z.enum(valueFormats);
const rules = z
	.object({
		required: z.boolean(),
		email: z.boolean(),
		url: z.boolean(),
		numeric: z.boolean(),
		minLength: z.number(),
		maxLength: z.number(),
		min: z.number(),
		max: z.number(),
		pattern: z.string()
	})
	.partial();
// One name in the signatures instead of the whole object at every field
tagSchemaId(rules, 'Rules');

const define = <P extends z.ZodObject>(name: string, description: string, props: P) => ({
	name,
	description,
	props
});

/**
 * A slot for another component: at runtime the same schema object (lang-core's `.ref` is the props schema), typed as
 * the element node the parent receives.
 */
const ref = <P extends z.ZodObject>(definition: { props: P }) =>
	definition.props as unknown as z.ZodType<SubComponentOf<z.infer<P>>>;

// --- sub-components first: parents reference their schemas ----------------------------------------------------------

const series = define(
	'Series',
	'One named series of numbers for BarChart and LineChart',
	z.object({ name: z.string(), values: z.array(z.number()) })
);
const column = define(
	'Column',
	'A Table column: key is the field of an object row (or the index of an array row)',
	z.object({
		key: z.string(),
		label: z.string(),
		format: format.optional(),
		align: z.enum(['left', 'center', 'right']).optional()
	})
);
const listItem = define(
	'ListItem',
	'One List entry',
	z.object({
		title: z.string(),
		description: z.string().optional(),
		trailing: z.string().optional()
	})
);
const step = define(
	'Step',
	'One Steps entry',
	z.object({
		title: z.string(),
		status: z.enum(['pending', 'active', 'done', 'error']).optional(),
		description: z.string().optional()
	})
);
const tab = define(
	'Tab',
	'One tab of Tabs',
	z.object({ label: z.string(), children: z.array(z.any()) })
);
const accordionItem = define(
	'AccordionItem',
	'One collapsible section of Accordion',
	z.object({ title: z.string(), children: z.array(z.any()), open: z.boolean().optional() })
);
const selectItem = define(
	'SelectItem',
	'One option of Select or RadioGroup',
	z.object({ value: z.string(), label: z.string() })
);
const button = define(
	'Button',
	'A button; without an action it sends its label to you',
	z.object({
		label: z.string(),
		action: action().optional(),
		variant: z.enum(['primary', 'secondary', 'ghost', 'danger']).optional(),
		disabled: z.boolean().optional()
	})
);
const buttons = define('Buttons', 'A row of buttons', z.object({ children: z.array(ref(button)) }));

// --- the library, in prompt order --------------------------------------------------------------------------------------

export const definitions = {
	// Layout
	Stack: define(
		'Stack',
		'Root and general container; rows wrap on narrow screens',
		z.object({
			children: z.array(z.any()),
			direction: z.enum(['column', 'row']).optional(),
			gap: z.enum(['sm', 'md', 'lg']).optional()
		})
	),
	Card: define(
		'Card',
		'A framed group with an optional title',
		z.object({
			children: z.array(z.any()),
			title: z.string().optional(),
			description: z.string().optional()
		})
	),
	Grid: define(
		'Grid',
		'Equal columns (1–4); one column on phones',
		z.object({ children: z.array(z.any()), columns: z.number().optional() })
	),
	Tabs: define('Tabs', 'Tabbed sections', z.object({ tabs: z.array(ref(tab)) })),
	Tab: tab,
	Accordion: define(
		'Accordion',
		'Collapsible sections',
		z.object({ items: z.array(ref(accordionItem)) })
	),
	AccordionItem: accordionItem,
	Separator: define('Separator', 'A horizontal rule', z.object({})),
	// Content
	Heading: define(
		'Heading',
		'A heading, level 1–4',
		z.object({ text: z.string(), level: z.number().optional() })
	),
	Text: define(
		'Text',
		'GitHub-flavored markdown text',
		z.object({ markdown: z.string(), variant: z.enum(['body', 'muted', 'small']).optional() })
	),
	Callout: define(
		'Callout',
		'A highlighted note',
		z.object({ text: z.string(), tone: tone.optional(), title: z.string().optional() })
	),
	Badge: define('Badge', 'A small label', z.object({ text: z.string(), tone: tone.optional() })),
	Code: define(
		'Code',
		'A code block with highlighting',
		z.object({ code: z.string(), language: z.string().optional() })
	),
	Image: define(
		'Image',
		'An image from otomo (/api/… URLs, data: URLs, or data/… files of an artifact)',
		z.object({ src: z.string(), alt: z.string(), caption: z.string().optional() })
	),
	AgentChip: define(
		'AgentChip',
		"An agent's avatar and name, by slug",
		z.object({ slug: z.string() })
	),
	// Data
	Table: define(
		'Table',
		'A sortable table; rows are arrays or objects (at most 1,000)',
		z.object({
			columns: z.array(ref(column)),
			rows: z.array(z.any()),
			caption: z.string().optional()
		})
	),
	Column: column,
	List: define(
		'List',
		'A list of items',
		z.object({ items: z.array(ref(listItem)), ordered: z.boolean().optional() })
	),
	ListItem: listItem,
	Stat: define(
		'Stat',
		'A key figure with an optional change',
		z.object({
			label: z.string(),
			value: z.union([z.string(), z.number()]),
			delta: z.string().optional(),
			trend: z.enum(['up', 'down', 'flat']).optional(),
			help: z.string().optional()
		})
	),
	Progress: define(
		'Progress',
		'A progress bar',
		z.object({ value: z.number(), max: z.number().optional(), label: z.string().optional() })
	),
	Steps: define(
		'Steps',
		'A sequence of steps with status',
		z.object({ items: z.array(ref(step)) })
	),
	Step: step,
	// Charts
	BarChart: define(
		'BarChart',
		'Bars per label, one bar group per series',
		z.object({
			labels: z.array(z.string()),
			series: z.array(ref(series)),
			stacked: z.boolean().optional(),
			horizontal: z.boolean().optional()
		})
	),
	LineChart: define(
		'LineChart',
		'Lines over labels (e.g. dates), one line per series',
		z.object({
			labels: z.array(z.string()),
			series: z.array(ref(series)),
			area: z.boolean().optional()
		})
	),
	PieChart: define(
		'PieChart',
		'Shares of a whole',
		z.object({
			labels: z.array(z.string()),
			values: z.array(z.number()),
			donut: z.boolean().optional()
		})
	),
	ScatterChart: define(
		'ScatterChart',
		'Points with x and y',
		z.object({
			points: z.array(z.object({ x: z.number(), y: z.number(), label: z.string().optional() })),
			xLabel: z.string().optional(),
			yLabel: z.string().optional()
		})
	),
	Series: series,
	VegaLite: define(
		'VegaLite',
		'Any other chart as a Vega-Lite v6 spec with inline data',
		z.object({ spec: z.record(z.string(), z.any()) })
	),
	// Forms
	Form: define(
		'Form',
		'Groups fields; the buttons inside send the field values with their action',
		z.object({
			name: z.string(),
			buttons: z.union([ref(button), ref(buttons)]),
			fields: z.array(z.any())
		})
	),
	FormControl: define(
		'FormControl',
		'A label (and hint) for one field',
		z.object({ label: z.string(), field: z.any(), hint: z.string().optional() })
	),
	Input: define(
		'Input',
		'A one-line text field (no passwords)',
		z.object({
			name: z.string(),
			placeholder: z.string().optional(),
			type: z.enum(['text', 'email', 'url', 'number', 'date']).optional(),
			rules: rules.optional(),
			value: reactive(z.string().optional())
		})
	),
	TextArea: define(
		'TextArea',
		'A multi-line text field',
		z.object({
			name: z.string(),
			placeholder: z.string().optional(),
			rules: rules.optional(),
			value: reactive(z.string().optional())
		})
	),
	Select: define(
		'Select',
		'A dropdown',
		z.object({
			name: z.string(),
			items: z.array(ref(selectItem)),
			placeholder: z.string().optional(),
			rules: rules.optional(),
			value: reactive(z.string().optional())
		})
	),
	SelectItem: selectItem,
	RadioGroup: define(
		'RadioGroup',
		'One choice from a few options',
		z.object({
			name: z.string(),
			items: z.array(ref(selectItem)),
			rules: rules.optional(),
			value: reactive(z.string().optional())
		})
	),
	CheckBox: define(
		'CheckBox',
		'A checkbox',
		z.object({ name: z.string(), label: z.string(), value: reactive(z.boolean().optional()) })
	),
	Switch: define(
		'Switch',
		'An on/off switch',
		z.object({ name: z.string(), label: z.string(), value: reactive(z.boolean().optional()) })
	),
	Slider: define(
		'Slider',
		'A number in a range',
		z.object({
			name: z.string(),
			min: z.number(),
			max: z.number(),
			step: z.number().optional(),
			value: reactive(z.number().optional())
		})
	),
	DatePicker: define(
		'DatePicker',
		'A date (YYYY-MM-DD)',
		z.object({ name: z.string(), rules: rules.optional(), value: reactive(z.string().optional()) })
	),
	// Actions
	Button: button,
	Buttons: buttons,
	FollowUps: define(
		'FollowUps',
		'Suggested next prompts; a click sends that prompt to you',
		z.object({ prompts: z.array(z.string()) })
	)
};

export type ComponentName = keyof typeof definitions;
/** The props a component receives, inferred from its schema. */
export type PropsOf<N extends ComponentName> = z.infer<(typeof definitions)[N]['props']>;

/** In prompt order. */
export const components: ComponentDefinition[] = Object.values(definitions);

export const componentGroups = [
	{
		name: 'Layout',
		components: ['Stack', 'Card', 'Grid', 'Tabs', 'Tab', 'Accordion', 'AccordionItem', 'Separator']
	},
	{
		name: 'Content',
		components: ['Heading', 'Text', 'Callout', 'Badge', 'Code', 'Image', 'AgentChip']
	},
	{
		name: 'Data',
		components: ['Table', 'Column', 'List', 'ListItem', 'Stat', 'Progress', 'Steps', 'Step']
	},
	{
		name: 'Charts',
		components: ['BarChart', 'LineChart', 'PieChart', 'ScatterChart', 'Series', 'VegaLite']
	},
	{
		name: 'Forms',
		notes: [
			'Rules is an object of validation rules: {required, email, url, numeric, minLength, maxLength, min, max, pattern}.'
		],
		components: [
			'Form',
			'FormControl',
			'Input',
			'TextArea',
			'Select',
			'SelectItem',
			'RadioGroup',
			'CheckBox',
			'Switch',
			'Slider',
			'DatePicker'
		]
	},
	{ name: 'Actions', components: ['Button', 'Buttons', 'FollowUps'] }
];

export const functions = [
	defineFunction({
		name: 'Format',
		description: "Formats a value in the user's locale",
		params: z.object({ value: z.any(), format }),
		returns: z.string(),
		fn: ({ value, format }) => formatValue(value, format)
	})
];

export const actions = [
	defineAction({
		name: 'Navigate',
		description:
			'Opens a page of otomo: agent, thread, artifact, inbox, library, jobs, job, knowledge, settings',
		params: z.object({ route: z.string(), id: z.string().optional() })
	}),
	defineAction({
		name: 'Compose',
		description: "Puts text into the user's message box; the user sends it",
		params: z.object({ text: z.string() })
	}),
	defineAction({
		name: 'Copy',
		description: 'Copies text to the clipboard',
		params: z.object({ text: z.string() })
	}),
	defineAction({
		name: 'Download',
		description: 'Downloads a data/… file of this artifact (artifacts only)',
		params: z.object({ path: z.string() })
	})
];

/** The names `@Navigate` accepts (spec 26 §6.6 `navigate`). */
export const navigateRoutes = [
	'agent',
	'agent.chat',
	'agent.computer',
	'agent.profile',
	'thread',
	'artifact',
	'inbox',
	'library',
	'jobs',
	'job',
	'knowledge',
	'knowledgeBase',
	'settings'
] as const;

const arrayOf = (properties: Record<string, unknown>) => ({
	type: 'array',
	items: { type: 'object', properties }
});
const str = { type: 'string' };
const num = { type: 'number' };

/** Read-only query tools (spec 27 §5.6, D77). `home.*` mirror the spec 26 home data scopes. */
export const queryTools: ToolSpec[] = [
	{
		name: 'home.agents',
		description: "The user's agents in rail order with their live status",
		inputSchema: { type: 'object', properties: {} },
		outputSchema: {
			type: 'object',
			properties: {
				agents: arrayOf({
					id: str,
					slug: str,
					name: str,
					status: str,
					group: { type: 'string', enum: ['needsYou', 'working', 'around', 'resting'] },
					activity: str,
					pending: num
				})
			}
		},
		annotations: { readOnlyHint: true }
	},
	{
		name: 'home.inbox',
		description: 'Pending approvals and questions',
		inputSchema: { type: 'object', properties: {} },
		outputSchema: {
			type: 'object',
			properties: {
				inbox: {
					type: 'object',
					properties: {
						count: num,
						items: arrayOf({ id: str, kind: str, agentId: str, summary: str })
					}
				}
			}
		},
		annotations: { readOnlyHint: true }
	},
	{
		name: 'home.threads',
		description: 'Recent threads, newest first',
		inputSchema: { type: 'object', properties: {} },
		outputSchema: {
			type: 'object',
			properties: {
				threads: {
					type: 'object',
					properties: {
						recent: arrayOf({ id: str, title: str, agentId: str, state: str, updatedAt: str })
					}
				}
			}
		},
		annotations: { readOnlyHint: true }
	},
	{
		name: 'home.jobs',
		description: 'Upcoming jobs and recent job runs',
		inputSchema: { type: 'object', properties: {} },
		outputSchema: {
			type: 'object',
			properties: {
				jobs: {
					type: 'object',
					properties: {
						upcoming: arrayOf({ id: str, name: str, agentId: str, nextRunAt: str }),
						recent: arrayOf({ jobId: str, state: str, endedAt: str })
					}
				}
			}
		},
		annotations: { readOnlyHint: true }
	},
	{
		name: 'home.artifacts',
		description: 'Pinned and recent artifacts',
		inputSchema: { type: 'object', properties: {} },
		outputSchema: {
			type: 'object',
			properties: {
				artifacts: {
					type: 'object',
					properties: {
						recent: arrayOf({ id: str, title: str, kind: str, agentId: str, updatedAt: str })
					}
				}
			}
		},
		annotations: { readOnlyHint: true }
	},
	{
		name: 'home.usage',
		description: 'Tokens and cost today and this week, per agent for the week',
		inputSchema: { type: 'object', properties: {} },
		outputSchema: {
			type: 'object',
			properties: {
				usage: {
					type: 'object',
					properties: {
						today: { type: 'object', properties: { tokens: num, cost: num } },
						week: { type: 'object', properties: { tokens: num, cost: num } },
						byAgent: arrayOf({ agentId: str, tokens: num, cost: num })
					}
				}
			}
		},
		annotations: { readOnlyHint: true }
	},
	{
		name: 'file',
		description:
			'Artifacts only: a data/… file of this artifact. JSON comes back as it is; CSV as {rows: [...]} with one object per row',
		inputSchema: { type: 'object', properties: { path: str }, required: ['path'] },
		outputSchema: {
			type: 'object',
			properties: { rows: { type: 'array', items: { type: 'object' } } }
		},
		annotations: { readOnlyHint: true }
	}
];

export const queryToolNames = queryTools.map((t) => t.name);
