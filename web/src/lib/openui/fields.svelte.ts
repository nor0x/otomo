import {
	builtInValidators,
	getFormValidation,
	parseStructuredRules,
	validate,
	type ParsedRule
} from '@openuidev/svelte-lang';
import { t, type MessageKey } from '#lib/i18n/t.ts';
import { getContext, onDestroy, setContext } from 'svelte';

// Shared plumbing of the form components (spec 27 §4.3): label ids and validation rules.

const idKey = Symbol('openui-field-id');
let next = 0;

/** FormControl: an id for its field, so the label names it. */
export function provideFieldId(): string {
	const id = `ou-field-${++next}`;
	setContext(idKey, id);
	return id;
}

/** A field's id: its FormControl's, or its own. */
export function fieldId(): string {
	return getContext<string | undefined>(idKey) ?? `ou-field-${++next}`;
}

const ruleMessages: Record<string, MessageKey> = {
	required: 'openui.rule.required',
	email: 'openui.rule.email',
	url: 'openui.rule.url',
	numeric: 'openui.rule.numeric',
	min: 'openui.rule.min',
	max: 'openui.rule.max',
	minLength: 'openui.rule.minLength',
	maxLength: 'openui.rule.maxLength',
	pattern: 'openui.rule.pattern'
};

/** The message of the first rule `value` breaks, in the user's language (lang-core's are English). */
export function ruleMessage(value: unknown, rules: ParsedRule[]): string | undefined {
	for (const rule of rules) {
		const check = Object.hasOwn(builtInValidators, rule.type)
			? builtInValidators[rule.type]
			: undefined;
		if (check?.(value, rule.arg))
			return t(ruleMessages[rule.type] ?? 'openui.rule.invalid', { arg: rule.arg ?? '' });
	}
	return validate(value, rules) && t('openui.rule.invalid');
}

/**
 * The field's validation error. Inside a Form the field registers with the form's validator, so a button checks the
 * whole form; outside one it checks itself on blur.
 */
export function useFieldRules(name: () => string, rules: () => unknown, value: () => unknown) {
	const form = getFormValidation();
	let local = $state<string | undefined>(undefined);
	const parsed = $derived(rules() ? parseStructuredRules(rules()) : []);

	$effect(() => {
		if (!form) return;
		const field = name();
		form.registerField(field, parsed, value);
		return () => form.unregisterField(field);
	});
	onDestroy(() => form?.unregisterField(name()));

	return {
		get current(): string | undefined {
			const failed = form ? form.getFieldError(name()) : local;
			return failed && ruleMessage(value(), parsed);
		},
		check(): void {
			if (form) form.validateField(name(), value(), parsed);
			else local = validate(value(), parsed);
		}
	};
}
