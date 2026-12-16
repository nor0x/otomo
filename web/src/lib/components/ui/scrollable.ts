import type { Attachment } from 'svelte/attachments';

/**
 * Makes a scrolling region reachable with the keyboard while its content overflows (spec 19 UI-14, WCAG 2.1.1;
 * axe `scrollable-region-focusable`): it then takes part in the Tab order, so arrow keys scroll it. A region that
 * fits keeps no tab stop. Use it on code blocks, logs and lists that scroll: `<pre {@attach scrollable}>`.
 */
export const scrollable: Attachment<HTMLElement> = (element) => {
	const ownTabIndex = element.getAttribute('tabindex');
	const update = () => {
		const overflows =
			element.scrollHeight > element.clientHeight + 1 ||
			element.scrollWidth > element.clientWidth + 1;
		if (overflows && !element.hasAttribute('tabindex')) element.setAttribute('tabindex', '0');
		else if (!overflows && ownTabIndex === null) element.removeAttribute('tabindex');
	};
	update();
	const resize = new ResizeObserver(update);
	resize.observe(element);
	const mutations = new MutationObserver(update);
	mutations.observe(element, { childList: true, subtree: true, characterData: true });
	return () => {
		resize.disconnect();
		mutations.disconnect();
	};
};
