<script lang="ts">
	import type { Component } from 'svelte';
	import PageHeader from './page-header.svelte';
	import EmptyState from './empty-state.svelte';
	import { t } from '#lib/i18n/t.ts';

	let { title, milestone, icon }: { title: string; milestone: string; icon?: Component } = $props();
</script>

<PageHeader {title} />
<EmptyState {icon} {title} body={t('common.comingSoon', { milestone })} />
