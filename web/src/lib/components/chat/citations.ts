// `[n]` citations in rendered assistant markdown (spec 11 §7): text like "[2]" whose number is a knowledge_search hit
// becomes a small button with `data-cite`. Code is left alone; already linked citations are skipped, so this can
// run again after every re-render.

const pattern = /\[(\d{1,3})\]/g;

export function linkCitations(root: HTMLElement, known: ReadonlySet<number>, label: string): void {
	const walker = root.ownerDocument.createTreeWalker(root, NodeFilter.SHOW_TEXT, {
		acceptNode(node) {
			const parent = node.parentElement;
			if (!parent || parent.closest('pre, code, [data-cite], a')) return NodeFilter.FILTER_REJECT;
			pattern.lastIndex = 0;
			return pattern.test(node.nodeValue ?? '') ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP;
		}
	});
	const nodes: Text[] = [];
	while (walker.nextNode()) nodes.push(walker.currentNode as Text);
	for (const node of nodes) {
		const text = node.nodeValue ?? '';
		const fragment = root.ownerDocument.createDocumentFragment();
		let last = 0;
		let changed = false;
		for (const match of text.matchAll(pattern)) {
			const n = Number(match[1]);
			if (!known.has(n)) continue;
			fragment.append(text.slice(last, match.index));
			const button = root.ownerDocument.createElement('button');
			button.type = 'button';
			button.dataset.cite = String(n);
			button.className =
				'mx-0.5 rounded-sm bg-muted px-1 align-baseline font-mono text-xs text-foreground hover:bg-accent';
			button.setAttribute('aria-label', `${label} ${n}`);
			button.textContent = `[${n}]`;
			fragment.append(button);
			last = match.index + match[0].length;
			changed = true;
		}
		if (!changed) continue;
		fragment.append(text.slice(last));
		node.replaceWith(fragment);
	}
}
