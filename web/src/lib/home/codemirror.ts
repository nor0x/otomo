import { basicSetup } from 'codemirror';
import { Annotation, EditorState, type Extension } from '@codemirror/state';
import { EditorView } from '@codemirror/view';
import { css } from '@codemirror/lang-css';
import { javascript } from '@codemirror/lang-javascript';
import { json } from '@codemirror/lang-json';
import { liquid } from '@codemirror/lang-liquid';

// CodeMirror for the home design code editor (spec 26 §6.4). Imported dynamically, so it is only loaded when the
// code editor opens.

function language(path: string): Extension {
	if (path.endsWith('.liquid') || path.endsWith('.html')) return liquid();
	if (path.endsWith('.css')) return css();
	if (path.endsWith('.json')) return json();
	if (path.endsWith('.js')) return javascript();
	return [];
}

// Follows the app's theme through its variables, in light and dark.
const theme = EditorView.theme({
	'&': { height: '100%', backgroundColor: 'var(--surface)', color: 'var(--foreground)' },
	'.cm-content': { fontFamily: 'var(--font-mono)', caretColor: 'var(--foreground)' },
	'.cm-gutters': {
		backgroundColor: 'var(--muted)',
		color: 'var(--muted-foreground)',
		borderRight: '1px solid var(--border)'
	},
	'.cm-activeLine, .cm-activeLineGutter': {
		backgroundColor: 'color-mix(in oklab, var(--muted) 60%, transparent)'
	},
	'&.cm-focused': { outline: '2px solid var(--ring)' }
});

interface Options {
	doc: string;
	path: string;
	label: string;
	onchange: (text: string) => void;
}

// Marks changes made from outside the editor, which are not reported back.
const external = Annotation.define<boolean>();

// Each editor's change handler, looked up per change so that a new state keeps reporting to it.
const changeHandlers = new WeakMap<EditorView, (text: string) => void>();

function state(
	doc: string,
	path: string,
	label: string,
	onchange: (text: string) => void
): EditorState {
	return EditorState.create({
		doc,
		extensions: [
			basicSetup,
			language(path),
			theme,
			EditorView.lineWrapping,
			EditorView.contentAttributes.of({ 'aria-label': label }),
			EditorView.updateListener.of((update) => {
				if (update.docChanged && !update.transactions.some((t) => t.annotation(external))) {
					onchange(update.state.doc.toString());
				}
			})
		]
	});
}

export function createEditor(parent: HTMLElement, options: Options): EditorView {
	const view = new EditorView({
		parent,
		state: state(options.doc, options.path, options.label, (text) =>
			changeHandlers.get(view)?.(text)
		)
	});
	changeHandlers.set(view, options.onchange);
	return view;
}

/** Shows another file: a fresh state, so undo history does not cross files. */
export function replaceDocument(view: EditorView, doc: string, path: string, label: string): void {
	view.setState(state(doc, path, label, (text) => changeHandlers.get(view)?.(text)));
}

/** Replaces the text after a change from outside (the visual editors), keeping the scroll position. */
export function setText(view: EditorView, doc: string): void {
	view.dispatch({
		changes: { from: 0, to: view.state.doc.length, insert: doc },
		annotations: external.of(true)
	});
}

export function gotoLine(view: EditorView, line: number, column: number): void {
	const target = view.state.doc.line(Math.min(Math.max(1, line), view.state.doc.lines));
	const at = Math.min(target.from + Math.max(0, column - 1), target.to);
	view.dispatch({ selection: { anchor: at }, scrollIntoView: true });
	view.focus();
}
