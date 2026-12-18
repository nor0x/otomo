import { describe, expect, it } from 'vitest';
import { sanitizeStyle } from './css.ts';

// Spec 26 §8.1 for rendered `style` attributes: what the server removes from CSS, the client removes from values
// that data bound into a template.

const asset = (path: string) => (path === 'assets/bg.png' ? '/api/home/assets/abc' : undefined);

describe('sanitizeStyle', () => {
	it('keeps plain declarations and custom properties', () => {
		expect(sanitizeStyle('color: red; --fill: 70%;  margin:0 auto', asset)).toBe(
			'color: red; --fill: 70%; margin: 0 auto'
		);
	});

	it('drops URLs other than pack assets and rewrites assets', () => {
		expect(sanitizeStyle('background: url(https://evil.example/x.png); color: red', asset)).toBe(
			'color: red'
		);
		expect(sanitizeStyle('background-image: url("asset:assets/bg.png")', asset)).toBe(
			'background-image: url("/api/home/assets/abc")'
		);
		expect(sanitizeStyle('background: url(asset:assets/missing.png)', asset)).toBe('');
		expect(sanitizeStyle("background: image-set('https://x.example/a.png' 1x)", asset)).toBe('');
		expect(sanitizeStyle('background: image-set(var(--x) 1x)', asset)).toBe('');
	});

	it('drops forbidden functions, properties, escapes and script URLs', () => {
		for (const bad of [
			'width: expression(alert(1))',
			'behavior: url(x.htc)',
			'-moz-binding: url(x)',
			'background: paint(x)',
			'background: \\75rl(x)',
			'color: red; } body { color: blue',
			'font-family: javascript:alert(1)',
			'@import "x"'
		])
			expect(sanitizeStyle(bad, asset), bad).not.toMatch(
				/expression|behavior|binding|paint|\\|}|javascript|@import/
			);
	});

	it('prefixes keyframe names like the server', () => {
		expect(sanitizeStyle('animation: pulse 1.5s ease-in-out infinite', asset)).toBe(
			'animation: home-pulse 1.5s ease-in-out infinite'
		);
		expect(sanitizeStyle('animation-name: none', asset)).toBe('animation-name: none');
	});
});
