<script lang="ts">
	import { resolveStateField } from '@openuidev/lang-core';
	import { getFormName, getOpenUIContext, type ComponentRenderProps } from '@openuidev/svelte-lang';

	// The fixtures' Input(name, placeholder?, value?): as the upstream test renderers, a bound $variable takes the
	// plain value and a form field is written with componentType "input".
	let {
		props,
		statementId
	}: ComponentRenderProps<{ name: string; placeholder?: string; value?: unknown }> = $props();
	const ui = getOpenUIContext();
	const formName = getFormName();

	function type(text: string) {
		const field = resolveStateField(
			props.name,
			props.value,
			ui.store,
			ui.evaluationContext,
			(name) => ui.getFieldValue(formName, name) as unknown,
			(name, next) => ui.setFieldValue(formName, undefined, name, next)
		);
		if (field.isReactive) field.setValue(text);
		else ui.setFieldValue(formName, 'input', props.name, text);
	}
</script>

<input data-statement={statementId} oninput={(event) => type(event.currentTarget.value)} />
