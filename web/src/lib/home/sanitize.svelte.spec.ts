import { describe, expect, it } from 'vitest';
import allowList from '../../../../src/Otomo.Server/Home/Catalog/template-allowlist.json';
import { TemplateSanitizer } from './sanitize.ts';
import { prepare } from './template-dom.ts';

// Spec 26 §8.2 (D70): template output keeps the allow-list's markup and loses everything that could run script or
// load from elsewhere.

const sanitizer = new TemplateSanitizer(allowList);
const assets = {
	asset: (path: string) => (path === 'assets/logo.png' ? '/api/home/assets/abc' : undefined)
};

function clean(html: string): string {
	const host = document.createElement('div');
	host.append(sanitizer.sanitize(html, assets));
	return host.innerHTML;
}

describe('TemplateSanitizer', () => {
	it('removes scripts, event handlers and script URLs', () => {
		const html = clean(
			'<p onclick="alert(1)">Hi<script>alert(2)</script></p><a href="javascript:alert(3)">x</a>' +
				'<img src="x" onerror="alert(4)"><style>body{}</style><iframe src="https://e.example"></iframe>' +
				'<svg><a href="javascript:alert(5)"><text>t</text></a><foreignObject><p>f</p></foreignObject>' +
				'<animate attributeName="href" values="javascript:alert(6)"></animate></svg>'
		);
		expect(html).not.toMatch(
			/script|onclick|onerror|javascript|<style|iframe|foreignobject|attributename="href"/i
		);
		expect(html).toContain('<p>Hi</p>');
	});

	it('keeps https links, pack assets and allowed attributes', () => {
		const html = clean(
			'<a href="https://example.com/a" class="x" data-k="1" aria-label="A">a</a>' +
				'<img src="asset:assets/logo.png" alt="Logo"><img src="asset:assets/none.png"><img src="https://e.example/t.png">' +
				'<progress value="3" max="10"></progress><svg viewBox="0 0 10 10"><use href="#a"></use><use href="https://e.example/s.svg#a"></use></svg>'
		);
		expect(html).toContain(
			'<a href="https://example.com/a" class="x" data-k="1" aria-label="A">a</a>'
		);
		expect(html).toContain('<img src="/api/home/assets/abc" alt="Logo">');
		expect(html).not.toContain('none.png');
		expect(html).not.toContain('e.example');
		expect(html).toContain('<progress value="3" max="10"></progress>');
		expect(html).toContain('<use href="#a"></use>');
	});

	it('sanitizes style attributes', () => {
		expect(clean('<div style="--fill: 70%; background: url(https://evil.example/)">x</div>')).toBe(
			'<div style="--fill: 70%">x</div>'
		);
	});

	it('keeps otomo-block with options and otomo-link, without handlers', () => {
		const html = clean(
			'<otomo-block type="agent" agent="@ada" size="72" frame="none" onclick="x()"></otomo-block>' +
				'<otomo-link to="inbox" class="alert">go</otomo-link><otomo-link href="javascript:alert(1)">bad</otomo-link>'
		);
		expect(html).toContain(
			'<otomo-block type="agent" agent="@ada" size="72" frame="none"></otomo-block>'
		);
		expect(html).toContain('<otomo-link to="inbox" class="alert">go</otomo-link>');
		expect(html).not.toMatch(/onclick|javascript/);
	});

	it('keeps option values that look like URL schemes, but not script URLs or other links', () => {
		const html = clean(
			'<otomo-block type="script:radar" frame="none"></otomo-block>' +
				'<otomo-block type="clock" format="HH:mm"></otomo-block>' +
				'<otomo-block type="image" src="javascript:alert(1)"></otomo-block>' +
				'<otomo-link href="ftp://example.com/x">ftp</otomo-link>'
		);
		expect(html).toContain('<otomo-block type="script:radar" frame="none"></otomo-block>');
		expect(html).toContain('<otomo-block type="clock" format="HH:mm"></otomo-block>');
		expect(html).toContain('<otomo-block type="image"></otomo-block>');
		expect(html).toContain('<otomo-link>ftp</otomo-link>');
	});
});

describe('prepare', () => {
	it('turns links into routes or external links and keys blocks', () => {
		const fragment = prepare(
			sanitizer.sanitize(
				'<otomo-link to="agent.chat" agent="@ada" class="talk">Talk</otomo-link>' +
					'<otomo-link to="thread" agent="@ada" thread="01900000-0000-7000-8000-000000000101">T</otomo-link>' +
					'<otomo-link href="https://example.com">Docs</otomo-link><a href="https://e.example">e</a>' +
					'<otomo-link to="agent" agent="@nobody">?</otomo-link>' +
					'<otomo-block type="clock"></otomo-block><otomo-block type="clock"></otomo-block><otomo-block type="agent" id="me"></otomo-block>',
				assets
			),
			[{ id: '01900000-0000-7000-8000-00000000000a', slug: 'ada' }]
		);
		const host = document.createElement('div');
		host.append(fragment);
		const links = [...host.querySelectorAll('a')];
		expect(links[0].getAttribute('href')).toBe(
			'/agents/01900000-0000-7000-8000-00000000000a/threads/new'
		);
		expect(links[0].className).toBe('talk');
		expect(links[1].getAttribute('href')).toBe(
			'/agents/01900000-0000-7000-8000-00000000000a/threads/01900000-0000-7000-8000-000000000101'
		);
		expect(links[2].hasAttribute('data-home-external')).toBe(true);
		expect(links[3].hasAttribute('data-home-external')).toBe(true);
		expect(links[4].hasAttribute('href')).toBe(false);
		expect(
			[...host.querySelectorAll('otomo-block')].map((b) => b.getAttribute('data-home-key'))
		).toEqual(['clock-0', 'clock-1', 'me']);
	});
});
