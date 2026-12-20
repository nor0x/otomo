/**
 * Builds the library spec and the "Interactive UI" prompt section from `schema.ts` with lang-core (spec 27 §5.2,
 * D76). Runs in Node (scripts/gen-openui.ts) and in tests; renderers are not needed, so components are null.
 */
import { createLibrary, defineComponent, generateSystemPrompt } from '@openuidev/lang-core';
import type { LibrarySpecFile } from './compat.ts';
import {
	LANG_VERSION,
	LIBRARY_ID,
	LIBRARY_VERSION,
	ROOT_COMPONENT,
	actions,
	componentGroups,
	components,
	functions,
	navigateRoutes,
	queryTools
} from './schema.ts';

export function buildCoreLibrary() {
	return createLibrary({
		id: LIBRARY_ID,
		root: ROOT_COMPONENT,
		components: components.map((c) => defineComponent({ ...c, component: null })),
		componentGroups,
		functions,
		actions
	});
}

export function buildLibrarySpec(): LibrarySpecFile {
	const library = buildCoreLibrary();
	const spec = library.toSpec();
	return {
		id: LIBRARY_ID,
		version: LIBRARY_VERSION,
		langVersion: LANG_VERSION,
		root: ROOT_COMPONENT,
		components: spec.components,
		functions: spec.functions,
		actions: spec.actions,
		tools: queryTools.map((t) => ({ name: t.name })),
		schema: library.toJSONSchema() as unknown as LibrarySpecFile['schema']
	};
}

const preamble = `You can show interactive UI in your answers: cards, tables, charts, forms and buttons, drawn by otomo in its own style. Write a UI as an OpenUI Lang program in a fenced code block with the info string \`openui\`:

\`\`\`openui
root = Stack([title, table])
title = Heading("Plans compared")
table = Table([Column("plan", "Plan"), Column("price", "Price", "currency")], [{plan: "Basic", price: 9}, {plan: "Pro", price: 29}])
\`\`\`

Use a UI when structure or interaction helps: comparisons, figures, charts, choices, forms the user fills in. Keep explanations in markdown outside the block. A message may have several blocks; each is its own program and starts with root. Most answers need no UI.`;

const examples = [
	`Example — a comparison with follow-ups:
\`\`\`openui
root = Stack([card, next])
card = Card([summary, chart], "Revenue, first half")
summary = Text("Revenue grew **38%**; June was the best month.")
chart = BarChart(["Jan", "Feb", "Mar", "Apr", "May", "Jun"], [Series("Revenue", [12, 15, 14, 18, 21, 25])])
next = FollowUps(["Break it down by region", "Forecast the second half"])
\`\`\``,
	`Example — a form that answers you:
\`\`\`openui
root = Card([form], "Report settings")
form = Form("report", send, [period, audience, notes])
period = FormControl("Period", Select("period", [SelectItem("q3", "Q3"), SelectItem("q4", "Q4")], null, {required: true}))
audience = FormControl("Audience", RadioGroup("audience", [SelectItem("team", "Team"), SelectItem("board", "Board")]))
notes = FormControl("Notes", TextArea("notes", "Anything to stress?"))
send = Button("Write the report", @ToAssistant("Write the report with these settings"), "primary")
\`\`\``,
	`Example — live data:
\`\`\`openui
root = Card([count, list], "Your agents")
data = Query("home.agents", {}, {agents: []}, 60)
count = Stat("Working now", @Count(@Filter(data.agents, "group", "==", "working")))
list = List(@Each(data.agents, "a", ListItem(a.name, a.activity, a.status)))
\`\`\``
];

const additionalRules = [
	'Put each program in its own ```openui block, never in other code blocks.',
	'There is no Mutation(): a UI reads data and sends messages, it never changes anything. To change something, the user asks you and you use your tools.',
	'The query tools are read-only; file works only in artifacts.',
	'The UI shows your text to the user as it is. Never put secrets in a UI, and never ask for passwords or API keys in a form: send the user to Settings for those.',
	"A @ToAssistant message is sent as the user's message when they click. Write it as the user would: short and specific. Form values are sent with it.",
	'Images: only /api/… URLs of otomo, data: URLs, or data/… files of an artifact.',
	'ask_user takes a program as ui (without the fence) when a question needs a form: its @ToAssistant answers the question, and you get the label, message, form values and context back.'
];

/** Edits to lang-core's prompt for what otomo leaves out (D77). Each must match exactly once, so an upstream change fails the generator. */
const edits: [string | RegExp, string][] = [
	[/\n## Mutation — Write Operations\n[\s\S]*?(?=\n## )/, ''],
	[/\n## Data Workflow\n[\s\S]*?(?=\n## )/, ''],
	[/Example — mutation \+ refresh \+ reset \(PREFERRED pattern\):\n```\n[\s\S]*?```\n\n/, ''],
	['- If a @Run(mutation) step fails, remaining steps are skipped (halt on failure)\n', ''],
	[
		'- @Run(ref: Query | Mutation) — Execute a Mutation or re-fetch a Query (ref must be a declared Query/Mutation)',
		'- @Run(ref: Query) — Re-fetch a Query (ref must be a declared Query)'
	],
	[
		'For form + mutation patterns (create, refresh, reset), see the Action section example above.\n\n',
		''
	],
	[
		'Always add validation rules to form fields used with Mutations.',
		'Add validation rules to form fields.'
	],
	[
		"Use these with Query() for read operations or Mutation() for write operations. The LLM decides which is appropriate based on the tool's purpose.",
		'Use these with Query(). They are read-only.'
	],
	[
		'Use ONLY the tools listed above in Query() and Mutation() calls.',
		'Use ONLY the tools listed above in Query() calls.'
	],
	[
		"If the user asks for functionality that doesn't match any available tool, use realistic mock data instead of fabricating a tool call.",
		'When no tool has the data, write the values you know as literals; never invent data.'
	]
];

function applyEdit(text: string, [pattern, replacement]: [string | RegExp, string]): string {
	const count =
		typeof pattern === 'string'
			? text.split(pattern).length - 1
			: [...text.matchAll(new RegExp(pattern.source, pattern.flags + 'g'))].length;
	if (count !== 1)
		throw new Error(
			`gen:openui: the prompt edit ${String(pattern)} matched ${count} times, not once`
		);
	return text.replace(pattern, () => replacement);
}

export function buildPrompt(spec: LibrarySpecFile = buildLibrarySpec()): string {
	const { components, functions, actions, root, id } = spec;
	const generated = generateSystemPrompt({
		library: {
			id,
			root,
			components,
			componentGroups,
			functions,
			actions,
			schema: spec.schema
		},
		promptOptions: {
			tools: queryTools,
			toolCalls: true,
			bindings: true,
			builtinFunctions: true,
			preamble,
			examples,
			additionalRules
		}
	});
	const edited = edits.reduce(applyEdit, generated);
	if (/Mutation/.test(edited.replace(/no Mutation\(\)/g, '')))
		throw new Error('gen:openui: the prompt still mentions Mutation');
	return edited.trim() + '\n';
}

/** The markers in `docs/guides/generative-ui.md` between which `gen:openui` writes the library reference. */
export const referenceMarkers = [
	'<!-- BEGIN library reference: generated by `npm --prefix web run gen:openui`, do not edit -->',
	'<!-- END library reference -->'
] as const;

/** The guide's library reference (spec 27 OU-10): every component, function, action and query tool of `schema.ts`. */
export function buildReference(spec: LibrarySpecFile = buildLibrarySpec()): string {
	const entry = (item: { signature: string; description?: string }) =>
		`- \`${item.signature}\`${item.description ? ` — ${item.description}` : ''}`;
	const lines: string[] = [
		`Library \`${spec.id}\` version ${spec.version}, OpenUI Lang ${spec.langVersion}. The root component is \`${spec.root}\`. Arguments are positional; \`?\` marks optional ones.`,
		''
	];
	for (const group of componentGroups) {
		lines.push(`### ${group.name}`, '');
		for (const name of group.components) {
			const component = spec.components[name];
			if (!component) throw new Error(`gen:openui: group ${group.name} names no component ${name}`);
			lines.push(entry(component));
		}
		for (const note of ('notes' in group ? group.notes : undefined) ?? []) lines.push('', note);
		lines.push('');
	}
	lines.push(
		'### Functions',
		'',
		"OpenUI's built-in functions (`@Count`, `@Sum`, `@Avg`, `@Min`, `@Max`, `@Round`, `@Sort`, `@Filter`, `@Each`, …) and otomo's:",
		'',
		...Object.values(spec.functions ?? {}).map((f) =>
			entry({ ...f, signature: `@${f.signature}` })
		),
		'',
		'### Actions',
		'',
		"OpenUI's built-in steps `@ToAssistant(message, context?)`, `@OpenUrl(url)`, `@Set($variable, value)`, `@Reset($variable…)` and `@Run(query)`, and otomo's:",
		'',
		...Object.values(spec.actions ?? {}).map((a) => entry({ ...a, signature: `@${a.signature}` })),
		'',
		`\`@Navigate\` takes these route names: ${navigateRoutes.map((r) => `\`${r}\``).join(', ')}.`,
		'',
		'### Query tools',
		'',
		'Read-only; `Query(tool, args, defaults, refreshSeconds?)` binds a program to one.',
		'',
		...queryTools.map((t) => `- \`${t.name}\` — ${t.description}`),
		''
	);
	return lines.join('\n');
}
