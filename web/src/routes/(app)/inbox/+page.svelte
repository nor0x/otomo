<script lang="ts">
	import { Inbox } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.inbox')} milestone="M3" icon={Inbox} />
