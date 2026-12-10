<script lang="ts">
	import { ChartColumn } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.usage')} milestone="M1" icon={ChartColumn} />
