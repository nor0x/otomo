<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import {
		createFormValidation,
		setFormNameContext,
		setFormValidationContext
	} from '@openuidev/svelte-lang';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Form'>> = $props();

	setFormNameContext(() => props.name);
	setFormValidationContext(createFormValidation());
</script>

<form
	class="flex min-w-0 flex-col gap-3"
	data-ou="Form"
	novalidate
	onsubmit={(event) => event.preventDefault()}
>
	{@render renderNode(props.fields)}
	<div class="flex flex-wrap gap-2">{@render renderNode(props.buttons)}</div>
</form>
