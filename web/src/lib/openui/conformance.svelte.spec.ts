import {
	parseStructuredRules,
	validate,
	type OpenUIError,
	type ParseResult
} from '@openuidev/svelte-lang';
import { describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import type { OpenUiAction } from './actions.ts';
import OpenUiBlock from './OpenUiBlock.svelte';
import { loadState } from './state.ts';
import {
	canonicalResult,
	differences,
	fixtureCases,
	fixtureFile,
	fixtureLibrary,
	same
} from './testing/fixtures.ts';

// The upstream OpenUI Lang 1.0 cases of the streaming, state and evaluation areas (spec 27 §5.3, OU-03), run
// through OpenUiBlock: it parses (chunk by chunk for streaming cases), reports its parse result and errors, and
// the interaction cases are typed and clicked in the rendered DOM.

type Dict = Record<string, unknown>;

const settle = async () => {
	for (let i = 0; i < 5; i++) await new Promise((resolve) => setTimeout(resolve, 0));
};

async function mount(source: string, streaming: boolean, extra: Dict = {}) {
	let snapshot: { result: ParseResult | null; errors: OpenUIError[] } = {
		result: null,
		errors: []
	};
	const actions: OpenUiAction[] = [];
	const props = {
		source,
		streaming,
		library: fixtureLibrary,
		// No tool provider: no query returns, as the fixtures expect at stream end.
		tools: null,
		onaction: (action: OpenUiAction) => actions.push(action),
		oninspect: (next: typeof snapshot) => (snapshot = next),
		...extra
	};
	const screen = await render(OpenUiBlock, props);
	await settle();
	return {
		screen,
		actions,
		snapshot: () => snapshot,
		update: async (next: Dict) => {
			await screen.rerender({ ...props, ...next });
			await settle();
		}
	};
}

function result(snapshot: { result: ParseResult | null; errors: OpenUIError[] }): Dict {
	if (!snapshot.result) throw new Error('OpenUiBlock reported no parse result.');
	return canonicalResult(snapshot.result, snapshot.errors);
}

describe('OpenUI conformance fixtures through OpenUiBlock', () => {
	for (const name of fixtureCases('streaming')) {
		it(`streaming/${name}`, async () => {
			const chunks = JSON.parse(fixtureFile(`streaming/${name}/chunks.json`)!) as string[];
			const expected = JSON.parse(fixtureFile(`streaming/${name}/expected.json`)!) as Dict;
			const block = await mount(chunks[0], true);
			let text = chunks[0];
			for (const chunk of chunks.slice(1)) {
				text += chunk;
				await block.update({ source: text });
			}
			await block.update({ source: text, streaming: false });
			expect(differences(expected, result(block.snapshot()))).toEqual([]);

			// Streaming equals parsing: the whole text at once gives the same.
			const batch = await mount(chunks.join(''), false);
			expect(differences(expected, result(batch.snapshot()))).toEqual([]);
		});
	}

	for (const area of ['state', 'evaluation']) {
		for (const name of fixtureCases(area)) {
			const id = `${area}/${name}`;
			const validation = fixtureFile(`${id}/validation.json`);
			if (validation) {
				it(`${id} (rules)`, () => {
					const { cases } = JSON.parse(validation) as {
						cases: { rules: unknown; value: unknown; valid: boolean }[];
					};
					const wrong = cases.filter(
						({ rules, value, valid }) =>
							(validate(value, parseStructuredRules(rules)) === undefined) !== valid
					);
					expect(wrong).toEqual([]);
				});
				continue;
			}

			it(id, async () => {
				const expected = JSON.parse(fixtureFile(`${id}/expected.json`)!) as Dict;
				const block = await mount(fixtureFile(`${id}/input.oui`)!, false);
				expect(differences(expected, result(block.snapshot()))).toEqual([]);
			});

			const interactions = fixtureFile(`${id}/interactions.json`);
			if (!interactions) continue;
			it(`${id} (interactions)`, async () => {
				const { interactions: steps, expected } = JSON.parse(interactions) as {
					interactions: Dict[];
					expected: { events?: Dict[]; state?: Dict };
				};
				const stateKey = `fixture.${id}.${Math.random()}`;
				const block = await mount(fixtureFile(`${id}/input.oui`)!, false, { stateKey });
				const root = block.screen.container;
				for (const step of steps) {
					if ('type' in step) {
						const [statement, text] = step.type as [string, string];
						const input = root.querySelector<HTMLInputElement>(
							`input[data-statement="${statement}"]`
						);
						if (!input) throw new Error(`Nothing rendered for ${statement}.`);
						input.value = text;
						input.dispatchEvent(new Event('input', { bubbles: true }));
					} else {
						const button = root.querySelector<HTMLButtonElement>(
							`button[data-statement="${String(step.click)}"]`
						);
						if (!button) throw new Error(`Nothing rendered for ${String(step.click)}.`);
						button.click();
					}
					await settle();
				}

				// The checked actions OpenUiBlock hands its surface, as the events the fixture lists.
				const events = block.actions.map((action) =>
					action.kind === 'send'
						? {
								type: 'continue_conversation',
								humanFriendlyMessage: action.message,
								formName: action.formName,
								formState: action.formState ?? {}
							}
						: { type: action.kind }
				);
				const want = expected.events ?? [];
				expect(events).toHaveLength(want.length);
				want.forEach((event, k) => {
					for (const [key, value] of Object.entries(event))
						expect(same(value, (events[k] as Dict)[key]), `${key} of event ${k}`).toBe(true);
				});
				const state = loadState(stateKey) ?? {};
				for (const [key, value] of Object.entries(expected.state ?? {}))
					expect(same(value, state[key]), `state ${key}`).toBe(true);
			});
		}
	}
});
