<script lang="ts">
	import { FileStack } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.artifacts')} milestone="M5" icon={FileStack} />
