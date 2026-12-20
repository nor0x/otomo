<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { getFormName, getFormValidation, getOpenUIContext } from '@openuidev/svelte-lang';
	import Button from '#lib/components/ui/button.svelte';
	import { getOpenUiHost, sendsToAssistant } from '../host.ts';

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

	// An action without steps falls back to sending the label (lang-core), so it sends too.
	const blocked = $derived(
		host.sendBlocked && (!props.action || sendsToAssistant(props.action)) ? host.sendBlocked : null
	);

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
	disabled={ui.isStreaming || props.disabled === true || !!blocked}
	title={blocked ?? undefined}
	data-ou="Button"
	onclick={click}
>
	{props.label}
</Button>
