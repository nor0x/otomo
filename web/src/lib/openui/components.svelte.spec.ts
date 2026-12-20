import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { OpenUiAction } from './actions.ts';
import { definitions } from './library/schema.ts';
import OpenUiBlock from './OpenUiBlock.svelte';

// Every component of the otomo library (spec 27 §4.3, OU-03) rendered through OpenUiBlock: what it shows, the
// accessible names of its controls, `$value` bindings, and what its actions send.

const settle = () => new Promise((resolve) => setTimeout(resolve, 20));

async function show(program: string, extra: Record<string, unknown> = {}) {
	const actions: OpenUiAction[] = [];
	const screen = await render(OpenUiBlock, {
		source: program,
		tools: null,
		onaction: (action: OpenUiAction) => actions.push(action),
		...extra
	});
	await settle();
	return { screen, actions, root: screen.container };
}

const tested = new Set<string>();
const covers = (...names: string[]) => names.forEach((n) => tested.add(n));

describe('OpenUI components', () => {
	it('disables controls that send when the host cannot send, with the reason as tooltip', async () => {
		const { root } = await show(
			`root = Stack([Button("Pick", @ToAssistant("Pick")), Button("Docs", @OpenUrl("https://example.com")), FollowUps(["More"])])`,
			{ sendBlocked: 'The thread of this artifact is archived.' }
		);
		const buttons = [...root.querySelectorAll('button')];
		const pick = buttons.find((b) => b.textContent?.trim() === 'Pick')!;
		const docs = buttons.find((b) => b.textContent?.trim() === 'Docs')!;
		const more = buttons.find((b) => b.textContent?.trim() === 'More')!;
		expect([pick.disabled, pick.title]).toEqual([true, 'The thread of this artifact is archived.']);
		expect([more.disabled, more.title]).toEqual([true, 'The thread of this artifact is archived.']);
		expect(docs.disabled).toBe(false);
	});

	it('lays out Stack, Card, Grid and Separator', async () => {
		covers('Stack', 'Card', 'Grid', 'Separator');
		const { root } = await show(`root = Stack([card, grid, line], "row", "lg")
card = Card([Text("Inside")], "Title", "A description")
grid = Grid([Text("One"), Text("Two"), Text("Three")], 3)
line = Separator()`);
		await expect.element(page.getByText('Title')).toBeVisible();
		await expect.element(page.getByText('A description')).toBeVisible();
		await expect.element(page.getByText('Inside')).toBeVisible();
		expect(root.querySelector('[data-ou="Stack"]')!.className).toContain('flex-row');
		expect(root.querySelector('[data-ou="Grid"]')!.className).toContain('lg:grid-cols-3');
		expect(root.querySelector('hr[data-ou="Separator"]')).not.toBeNull();
	});

	it('shows Heading, Text, Callout and Badge', async () => {
		covers('Heading', 'Text', 'Callout', 'Badge');
		await show(
			`root = Stack([Heading("Report", 1), Text("Some **bold** words", "muted"), Callout("Check this", "warning", "Note"), Badge("New", "success")])`
		);
		await expect.element(page.getByRole('heading', { name: 'Report', level: 2 })).toBeVisible();
		await expect.element(page.getByText('bold')).toHaveProperty('tagName', 'STRONG');
		await expect.element(page.getByRole('note')).toBeVisible();
		expect(page.getByRole('note').element().textContent).toMatch(/Note\s*Check this/);
		await expect.element(page.getByText('New')).toBeVisible();
	});

	it('switches Tabs and opens Accordion items', async () => {
		covers('Tabs', 'Tab', 'Accordion', 'AccordionItem');
		await show(`root = Stack([tabs, acc])
tabs = Tabs([Tab("First", [Text("Alpha")]), Tab("Second", [Text("Beta")])])
acc = Accordion([AccordionItem("More", [Text("Hidden detail")]), AccordionItem("Open one", [Text("Shown")], true)])`);
		await expect
			.element(page.getByRole('tab', { name: 'First' }))
			.toHaveAttribute('aria-selected', 'true');
		await expect.element(page.getByText('Alpha')).toBeVisible();
		await page.getByRole('tab', { name: 'Second' }).click();
		await expect.element(page.getByText('Beta')).toBeVisible();
		await expect.element(page.getByRole('tabpanel')).toHaveTextContent('Beta');
		await expect.element(page.getByText('Shown')).toBeVisible();
		await expect.element(page.getByText('Hidden detail')).not.toBeVisible();
		await page.getByText('More').click();
		await expect.element(page.getByText('Hidden detail')).toBeVisible();
	});

	it('shows Code that cannot close its own fence', async () => {
		covers('Code');
		const { root } = await show('root = Code("a ``` b\\nline two", "js")');
		expect(root.querySelector('pre')!.textContent).toContain('a ``` b\nline two');
	});

	it('loads only allowed images and shows others as text', async () => {
		covers('Image');
		const pixel =
			'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=';
		const { root } = await show(
			`root = Stack([Image("${pixel}", "A dot", "Caption"), Image("https://tracker.example/p.gif", "Remote")])`
		);
		await expect.element(page.getByRole('img', { name: 'A dot' })).toBeVisible();
		await expect.element(page.getByText('Caption')).toBeVisible();
		await expect.element(page.getByText('Image: Remote')).toBeVisible();
		expect(root.innerHTML).not.toContain('tracker.example');
	});

	it('shows an unknown AgentChip as plain text', async () => {
		covers('AgentChip');
		await show('root = AgentChip("nobody")');
		await expect.element(page.getByText('@nobody')).toBeVisible();
	});

	it('formats, sorts and pages a Table', async () => {
		covers('Table', 'Column');
		const rows = Array.from(
			{ length: 60 },
			(_, i) => `{name: "n${String(i).padStart(2, '0')}", price: ${i}}`
		);
		await show(
			`root = Table([Column("name", "Name"), Column("price", "Price", "currency")], [${rows.join(', ')}], "Prices")`
		);
		await expect.element(page.getByRole('table')).toBeVisible();
		await expect.element(page.getByText('Prices')).toBeVisible();
		await expect.element(page.getByText('Page 1 of 2')).toBeVisible();
		await expect.element(page.getByRole('cell', { name: '$5.00' })).toBeVisible();
		await page.getByRole('button', { name: 'Price' }).click();
		await page.getByRole('button', { name: 'Price' }).click();
		await expect
			.element(page.getByRole('columnheader', { name: /Price/ }))
			.toHaveAttribute('aria-sort', 'descending');
		await expect.poll(() => page.getByRole('row').nth(1).element().textContent).toMatch(/^\s*n59/);
		await page.getByRole('button', { name: 'Next' }).click();
		await expect.element(page.getByText('Page 2 of 2')).toBeVisible();
	});

	it('shows List, Stat, Progress and Steps', async () => {
		covers('List', 'ListItem', 'Stat', 'Progress', 'Steps', 'Step');
		await show(`root = Stack([list, stat, bar, steps])
list = List([ListItem("Milk", "Two litres", "€2"), ListItem("Bread")], true)
stat = Stat("Revenue", 1200, "+12%", "up", "This quarter")
bar = Progress(30, 60, "Upload")
steps = Steps([Step("Plan", "done"), Step("Build", "active", "Now"), Step("Ship")])`);
		expect(page.getByRole('list').first().element().textContent).toMatch(/Milk\s*Two litres\s*€2/);
		await expect.element(page.getByText('1200')).toBeVisible();
		await expect.element(page.getByText('▲ +12%')).toBeVisible();
		await expect
			.element(page.getByRole('progressbar', { name: 'Upload' }))
			.toHaveAttribute('aria-valuenow', '30');
		await expect.element(page.getByText('Build')).toBeVisible();
		await expect
			.element(page.getByRole('listitem').filter({ hasText: 'Build' }))
			.toHaveAttribute('aria-current', 'step');
	});

	it('draws charts with their data as a table', async () => {
		covers('BarChart', 'LineChart', 'PieChart', 'ScatterChart', 'Series', 'VegaLite');
		const { root } = await show(`root = Stack([bar, line, pie, dots, vega])
bar = BarChart(["Q1", "Q2"], [Series("Sales", [3, 5])], false, true)
line = LineChart(["Mon", "Tue"], [Series("A", [1, 2]), Series("B", [2, 1])], true)
pie = PieChart(["Yes", "No"], [7, 3], true)
dots = ScatterChart([{x: 1, y: 2, label: "p"}], "X", "Y")
vega = VegaLite({mark: "bar", data: {values: [{a: "x", b: 1}]}, encoding: {x: {field: "a"}, y: {field: "b"}}})`);
		expect(root.querySelectorAll('[data-testid="openui-chart"]')).toHaveLength(5);
		await expect
			.poll(() => root.querySelectorAll('[data-testid="openui-chart"][data-state="ready"]').length)
			.toBe(5);
		await page.getByText('Data as a table').first().click();
		await expect.element(page.getByRole('cell', { name: 'Sales' }).first()).toBeVisible();
	});

	it('binds form fields to $variables and labels them', async () => {
		covers(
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
		);
		await show(`$name = "Ada"
$size = "m"
root = Stack([form, echo])
echo = Text("Hello " + $name + ", size " + $size)
form = Form("order", Button("Order"), [
  FormControl("Name", Input("name", "Your name", "text", {required: true}, $name), "As on the card"),
  FormControl("Notes", TextArea("notes", "Anything else")),
  FormControl("Size", Select("size", [SelectItem("s", "Small"), SelectItem("m", "Medium")], "Pick", {}, $size)),
  FormControl("Colour", RadioGroup("colour", [SelectItem("red", "Red"), SelectItem("blue", "Blue")])),
  CheckBox("gift", "Gift wrap"),
  Switch("fast", "Express"),
  FormControl("Quantity", Slider("qty", 1, 10, 1)),
  FormControl("Date", DatePicker("date"))
])`);
		const name = page.getByLabelText('Name');
		await expect.element(name).toHaveValue('Ada');
		await expect.element(page.getByText('As on the card')).toBeVisible();
		await name.fill('Grace');
		await expect.element(page.getByText('Hello Grace, size m')).toBeVisible();
		await page.getByLabelText('Size').selectOptions('s');
		await expect.element(page.getByText('Hello Grace, size s')).toBeVisible();
		await expect
			.element(page.getByLabelText('Notes'))
			.toHaveAttribute('placeholder', 'Anything else');
		await page.getByRole('radio', { name: 'Blue' }).click();
		await expect.element(page.getByRole('radiogroup', { name: 'Colour' })).toBeVisible();
		await page.getByRole('checkbox', { name: 'Gift wrap' }).click();
		await expect.element(page.getByRole('switch', { name: 'Express' })).toBeVisible();
		await expect.element(page.getByRole('slider', { name: 'Quantity' })).toHaveValue('1');
		await expect.element(page.getByLabelText('Date')).toHaveAttribute('type', 'date');
	});

	it('sends a form only when its rules pass', async () => {
		covers('Button', 'Buttons');
		const { actions } =
			await show(`root = Form("contact", Buttons([send, Button("Later", @ToAssistant("Later"), "ghost")]), [FormControl("Email", Input("email", "", "email", {required: true, email: true}))])
send = Button("Send", @ToAssistant("Send it", {topic: "contact"}), "primary")`);
		await page.getByRole('button', { name: 'Send' }).click();
		await settle();
		expect(actions).toEqual([]);
		await expect.element(page.getByText('Required.')).toBeVisible();
		await expect.element(page.getByLabelText('Email')).toHaveAttribute('aria-invalid', 'true');
		await page.getByLabelText('Email').fill('a@b.co');
		await page.getByRole('button', { name: 'Send' }).click();
		await settle();
		expect(actions).toEqual([
			{
				kind: 'send',
				label: 'Send',
				message: 'Send it',
				formName: 'contact',
				formState: { contact: { email: { value: 'a@b.co' } } },
				context: { topic: 'contact' }
			}
		]);
	});

	it('sends a follow-up with its text', async () => {
		covers('FollowUps');
		const { actions } = await show('root = FollowUps(["Tell me more", "Compare plans"])');
		await page.getByRole('button', { name: 'Compare plans' }).click();
		await settle();
		expect(actions).toMatchObject([
			{ kind: 'send', label: 'Compare plans', message: 'Compare plans' }
		]);
	});

	it('disables controls while the program streams', async () => {
		await show('root = Stack([Button("Go"), Input("x")])', { streaming: true });
		await expect.element(page.getByRole('button', { name: 'Go' })).toBeDisabled();
		await expect.element(page.getByRole('textbox')).toBeDisabled();
	});

	it('has a test for every component of the library', () => {
		expect([...tested].sort()).toEqual(Object.keys(definitions).sort());
	});
});

describe('OpenUiBlock', () => {
	it('shows an error card for a program that renders nothing', async () => {
		await show('root = Chartt([1, 2])');
		await expect
			.element(page.getByTestId('openui-error'))
			.toHaveTextContent('This UI could not be shown.');
	});

	it('refuses programs over the size limit', async () => {
		await show(`root = Text("${'x'.repeat(70_000)}")`);
		await expect.element(page.getByTestId('openui-too-large')).toBeVisible();
	});

	it('refuses programs with too many statements', async () => {
		const lines = Array.from({ length: 2001 }, (_, i) => `t${i} = Text("${i}")`);
		await show(`root = Stack([t0])\n${lines.join('\n')}`);
		await expect.element(page.getByTestId('openui-too-large')).toBeVisible();
	});

	it('shows the source from its menu', async () => {
		await show('root = Text("Hi")');
		await page.getByRole('button', { name: 'UI options' }).click();
		await page.getByRole('menuitem', { name: 'Show source' }).click();
		await expect.element(page.getByTestId('openui-source')).toHaveTextContent('root = Text("Hi")');
	});

	it('offers Save as artifact only with a handler', async () => {
		let saved = 0;
		await show('root = Text("Hi")', { onsave: () => saved++ });
		await page.getByRole('button', { name: 'UI options' }).click();
		await page.getByRole('menuitem', { name: 'Save as artifact' }).click();
		expect(saved).toBe(1);
	});

	it('keeps state per key in sessionStorage', async () => {
		const program = 'root = Input("q", "Search", "text", {}, $q)';
		const first = await show(program, { stateKey: 'spec.keep' });
		await page.getByRole('textbox').fill('kept');
		await settle();
		await first.screen.unmount();
		await show(program, { stateKey: 'spec.keep' });
		await expect.element(page.getByRole('textbox')).toHaveValue('kept');
	});

	it('refuses a javascript: link', async () => {
		const { actions } = await show('root = Button("Open", @OpenUrl("javascript:alert(1)"))');
		await page.getByRole('button', { name: 'Open' }).click();
		await settle();
		expect(actions).toEqual([]);
	});

	it('runs a query through its tools once the stream ends', async () => {
		const calls: string[] = [];
		const tools = {
			'home.agents': () => {
				calls.push('home.agents');
				return Promise.resolve({ agents: [{ name: 'Iris' }, { name: 'Otto' }] });
			}
		};
		const program = `data = Query("home.agents", {}, {agents: []})
root = List(@Each(data.agents, "a", ListItem(a.name)))`;
		const block = await show(program, { tools, streaming: true });
		expect(calls).toEqual([]);
		await block.screen.rerender({ source: program, tools, streaming: false });
		await expect.element(page.getByText('Otto')).toBeVisible();
		expect(calls).toEqual(['home.agents']);
	});

	it('renders HTML in a Text inert', async () => {
		await show('root = Text("<img src=x onerror=alert(1)> <script>alert(2)</script>")');
		await expect.element(page.getByTestId('openui-block')).toBeVisible();
		const image = document.querySelector('[data-ou="Text"] img');
		expect(image?.getAttribute('src') ?? null).toBeNull();
		expect(image?.getAttribute('onerror') ?? null).toBeNull();
		expect(document.querySelector('[data-ou="Text"] script')).toBeNull();
	});
});
