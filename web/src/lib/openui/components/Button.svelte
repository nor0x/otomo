<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { getFormName, getFormValidation, getOpenUIContext } from '@openuidev/svelte-lang';
	import Button from '#lib/components/ui/button.svelte';
	import { getOpenUiHost } from '../host.ts';

	let { props }: ComponentRenderProps<PropsOf<'Button'>> = $props();

	const ui = getOpenUIContext();
	const host = getOpenUiHost();
	const formName = getFormName();
	const validation = getFormValidation();
	const variants = {
		primary: 'default',
		secondary: 'secondary',
		ghost: 'ghost',
		danger: 'destructive'
	} as const;

	function click() {
		// A form's rules run first: an invalid form shows its errors and sends nothing (spec 27 §6.3).
		if (validation && !validation.validateForm()) return;
		host.pressed = props.label;
		void ui.triggerAction(props.label, formName, props.action);
	}
</script>

<Button
	variant={variants[props.variant ?? 'secondary']}
	size="sm"
	disabled={ui.isStreaming || props.disabled === true}
	data-ou="Button"
	onclick={click}
>
	{props.label}
</Button>
