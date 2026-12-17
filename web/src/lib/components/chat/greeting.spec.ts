import { describe, expect, it } from 'vitest';
import { greetingText } from './greeting.ts';

describe('greetingText (spec 23 §7.5)', () => {
	it('greets with the name and the description', () => {
		expect(greetingText('Ada', 'I do web research and reports.')).toBe(
			"Hi, I'm Ada. I do web research and reports."
		);
	});

	it('ends the description with a period when it has none', () => {
		expect(greetingText('Ada', 'Writes reports')).toBe("Hi, I'm Ada. Writes reports.");
	});

	it('greets with the name alone without a description', () => {
		expect(greetingText('Ada', '  ')).toBe("Hi, I'm Ada.");
		expect(greetingText('Ada', null)).toBe("Hi, I'm Ada.");
	});
});
