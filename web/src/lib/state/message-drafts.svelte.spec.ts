import { afterEach, describe, expect, it, vi } from 'vitest';
import { MessageDraft, clearMessageDrafts, messageDraft } from './message-drafts.svelte.ts';

/** Ada's new-chat draft as a reloaded page reads it: from sessionStorage alone. */
const reloaded = () => new MessageDraft('otomo.draft.ada.new');

describe('message drafts', () => {
	afterEach(() => {
		vi.restoreAllMocks();
		clearMessageDrafts();
	});

	it('keeps one draft per agent, thread and new chat', () => {
		messageDraft('ada', 't1').text = 'for t1';
		messageDraft('ada', null).text = 'for a new chat';

		expect(messageDraft('ada', 't1').text).toBe('for t1');
		expect(messageDraft('ada', null).text).toBe('for a new chat');
		expect(messageDraft('ada', 't2').text).toBe('');
		expect(messageDraft('bob', null).text).toBe('');
	});

	it('survives a reload until it is cleared', () => {
		messageDraft('ada', null).text = 'half a thought';
		expect(reloaded().text).toBe('half a thought');

		messageDraft('ada', null).text = '';
		expect(reloaded().text).toBe('');
	});

	it('keeps the text in memory when storage refuses it, and no older text for a reload', () => {
		const draft = messageDraft('ada', null);
		draft.text = 'short';
		vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
			throw new DOMException('full', 'QuotaExceededError');
		});
		draft.text = 'too long';

		expect(messageDraft('ada', null).text).toBe('too long');
		expect(reloaded().text).toBe('');
	});

	it('puts composed text above what the user typed', () => {
		const draft = messageDraft('ada', null);
		draft.text = 'my notes';
		draft.compose('/summarize ');
		expect(draft.text).toBe('/summarize\n\nmy notes');
	});

	it('replaces composed text the user did not change', () => {
		const draft = messageDraft('ada', null);
		draft.compose('/one ');
		draft.compose('/two ');
		expect(draft.text).toBe('/two ');

		draft.text = '/two apples';
		draft.compose('/three ');
		expect(draft.text).toBe('/three\n\n/two apples');
	});

	it('forgets everything on sign-out, also drafts of before a reload', () => {
		const shown = messageDraft('ada', 't1');
		shown.text = 'secret';
		sessionStorage.setItem('otomo.draft.ada.new', 'from before the reload');
		sessionStorage.setItem('otomo.other', 'stays');
		clearMessageDrafts();

		expect(shown.text).toBe('');
		expect(messageDraft('ada', 't1').text).toBe('');
		expect(messageDraft('ada', null).text).toBe('');
		expect(sessionStorage.getItem('otomo.other')).toBe('stays');
		sessionStorage.removeItem('otomo.other');
	});
});
