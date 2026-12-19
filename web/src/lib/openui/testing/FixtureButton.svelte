<script lang="ts">
	import {
		getFormName,
		getOpenUIContext,
		type ActionPlan,
		type ComponentRenderProps
	} from '@openuidev/svelte-lang';

	// The fixtures' Button(label, action?): triggers its action with the enclosing form.
	let { props, statementId }: ComponentRenderProps<{ label: string; action?: ActionPlan }> =
		$props();
	const ui = getOpenUIContext();
	const formName = getFormName();
</script>

<button
	type="button"
	data-statement={statementId}
	onclick={() => void ui.triggerAction(props.label, formName, props.action)}
>
	{props.label}
</button>
