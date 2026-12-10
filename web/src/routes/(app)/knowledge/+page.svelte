<script lang="ts">
	import { BookOpen } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.knowledge')} milestone="M4" icon={BookOpen} />
