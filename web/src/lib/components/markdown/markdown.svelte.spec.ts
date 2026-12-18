import { describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { setMentionDirectory } from '#lib/mentions/directory.svelte.ts';
import Markdown from './markdown.svelte';

declare global {
	interface Window {
		__xss?: number;
	}
}

async function mount(source: string, streaming = false) {
	const jobs: Promise<void>[] = [];
	const screen = await render(Markdown, {
		source,
		streaming,
		onenhanced: (p: Promise<void>) => jobs.push(p)
	});
	const root = screen.container.querySelector<HTMLElement>('[data-testid="markdown"]')!;
	const settle = async () => {
		await new Promise((r) => setTimeout(r, 0));
		await Promise.all(jobs.splice(0));
	};
	await settle();
	return { screen, root, settle };
}

const attacks = [
	'<script>window.__xss = 1</script>',
	'<img src="x" onerror="window.__xss = 2">',
	'[click](javascript:window.__xss=3)',
	'<a href="javascript:window.__xss=4">x</a>',
	'<svg onload="window.__xss=5"><circle r="5"/></svg>',
	'<iframe src="javascript:window.__xss=6"></iframe>',
	'<details open ontoggle="window.__xss=7">x</details>',
	'<div style="position:fixed;inset:0">overlay</div>',
	'<form action="https://evil.example"><button formaction="javascript:window.__xss=8">go</button></form>',
	'$\\href{javascript:window.__xss=9}{x}$',
	'```mermaid\ngraph TD; A-->B; click A callback "javascript:window.__xss=10"\n```',
	'<math><mtext><table><mglyph><style><img src=x onerror="window.__xss=11">'
];

describe('markdown renderer (UI-07)', () => {
	it('renders XSS attempts inert', async () => {
		window.__xss = undefined;
		const { root, settle } = await mount(attacks.join('\n\n'));
		await settle();
		await new Promise((r) => setTimeout(r, 200));

		expect(window.__xss).toBeUndefined();
		expect(
			root.querySelector('script, iframe, form, style:not(svg style), object, embed')
		).toBeNull();
		for (const el of root.querySelectorAll('*')) {
			for (const attr of el.attributes) {
				expect(attr.name.startsWith('on'), `${el.tagName} ${attr.name}`).toBe(false);
				// data-* attributes hold source text (math, diagrams) and never execute.
				if (!attr.name.startsWith('data-'))
					expect(
						attr.value.toLowerCase().includes('javascript:'),
						`${el.tagName} ${attr.name}`
					).toBe(false);
			}
			if (!el.closest('.md-math, .md-mermaid, .shiki'))
				expect(el.hasAttribute('style')).toBe(false);
		}
	});

	it('does not load remote images and marks external links', async () => {
		const { root } = await mount(
			'![chart](https://tracker.example/p.png?secret=1)\n\n<img src="https://tracker.example/x.png">\n\n[docs](https://docs.example.com/a) and [home](/agents)'
		);
		for (const img of root.querySelectorAll('img')) expect(img.getAttribute('src')).toBeNull();
		expect(root.querySelector('a.md-image-link')?.textContent).toBe('Image: chart');
		const external = root.querySelector<HTMLAnchorElement>('a[href="https://docs.example.com/a"]')!;
		expect(external.target).toBe('_blank');
		expect(external.rel).toBe('noopener noreferrer');
		expect(external.title).toBe('docs.example.com');
		const internal = root.querySelector<HTMLAnchorElement>('a[href="/agents"]')!;
		expect(internal.target).toBe('');
		expect(internal.rel).toBe('noopener noreferrer');
	});

	it('renders GFM tables, task lists, highlighted code and math', async () => {
		const { root, settle } = await mount(
			'| a | b |\n|---|---|\n| 1 | 2 |\n\n- [x] done\n- [ ] todo\n\n```ts\nconst answer: number = 42;\n```\n\nEuler: $e^{i\\pi}+1=0$'
		);
		await settle();
		expect(root.querySelectorAll('table td')).toHaveLength(2);
		expect(root.querySelectorAll('input[type="checkbox"][disabled]')).toHaveLength(2);
		expect(root.querySelector('.md-code .shiki')).not.toBeNull();
		expect(root.querySelector('.md-code-bar button')?.textContent).toBe('Copy');
		expect(root.querySelector('.md-math .katex')).not.toBeNull();
	});

	it('renders diagrams and math whose source looks like markup to the sanitizer', async () => {
		// `-->` and `]>` in an attribute value make DOMPurify drop the attribute; the source must survive.
		const { root, settle } = await mount(
			'```mermaid\ngraph TD; A-->B; B-->C\n```\n\nInterval: $[a,b]>0$\n\n$$x \\to y --> z$$'
		);
		await settle();
		await expect
			.poll(() => root.querySelector('.md-mermaid svg'), { timeout: 10000 })
			.not.toBeNull();
		const formulas = [...root.querySelectorAll('.md-math')];
		expect(formulas).toHaveLength(2);
		for (const formula of formulas) {
			expect(formula.querySelector('.katex')).not.toBeNull();
			expect(formula.querySelector('.katex-error')).toBeNull();
		}
		expect(formulas[0].querySelector('annotation')?.textContent).toBe('[a,b]>0');
	});

	it('enhances code without an onenhanced listener, as the chat uses it', async () => {
		const screen = await render(Markdown, { source: '```js\nconsole.log(1);\n```' });
		await expect
			.poll(() => screen.container.querySelector('.md-code[data-highlighted] .shiki'), {
				timeout: 5000
			})
			.not.toBeNull();
	});

	it('renders a partial code fence as code while streaming and keeps finished blocks in place', async () => {
		const { screen, root, settle } = await mount('Intro paragraph.\n\n```python\ndef f(', true);
		const intro = root.querySelector('p')!;
		expect(intro.textContent).toBe('Intro paragraph.');
		const code = root.querySelector('.md-code code')!;
		expect(code.textContent).toBe('def f(');
		expect(root.textContent).not.toContain('```');
		expect(root.querySelector('.shiki')).toBeNull(); // still streaming: plain

		await screen.rerender({
			source: 'Intro paragraph.\n\n```python\ndef f(x):\n    return x',
			streaming: true
		});
		await settle();
		expect(root.querySelector('p')).toBe(intro); // the finished block was not re-rendered
		expect(root.querySelector('.md-code code')!.textContent).toBe('def f(x):\n    return x');
		expect(root.querySelector('.shiki')).toBeNull();

		await screen.rerender({
			source: 'Intro paragraph.\n\n```python\ndef f(x):\n    return x\n```\n\nAfter',
			streaming: true
		});
		await settle();
		expect(root.querySelector('p')).toBe(intro);
		expect(root.querySelector('.md-code .shiki')).not.toBeNull();
		expect(root.querySelectorAll('p')[1].textContent).toBe('After');
	});

	it('turns @slug of a known agent into a chip with its static avatar (spec 23 §7.6)', async () => {
		setMentionDirectory([
			{
				id: '0190a000-0000-7000-8000-000000000001',
				name: 'Researcher',
				slug: 'researcher',
				description: 'Finds sources',
				appearance: { avatarSeed: null }
			}
		]);
		const { root } = await mount(
			'Ask @Researcher, not @nobody or `@researcher` or mail@researcher.example.'
		);
		const chips = root.querySelectorAll<HTMLAnchorElement>('[data-testid="mention-chip"]');
		expect(chips).toHaveLength(1);
		expect(chips[0].getAttribute('href')).toBe(
			'/agents/0190a000-0000-7000-8000-000000000001/profile'
		);
		expect(chips[0].textContent).toBe('@researcher');
		expect(chips[0].title).toBe('Researcher — Finds sources');
		const img = chips[0].querySelector('img')!;
		expect(img.getAttribute('alt')).toBe('');
		expect(img.getAttribute('src')).toMatch(/^data:image\/svg\+xml/);
		// Unknown agents, code and e-mail addresses stay text.
		expect(root.textContent).toContain('@nobody');
		expect(root.querySelector('code')?.textContent).toBe('@researcher');
		expect(root.textContent).toContain('mail@researcher.example');
		setMentionDirectory([]);
	});
});
