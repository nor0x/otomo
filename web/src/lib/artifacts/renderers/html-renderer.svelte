<script lang="ts">
	import { artifactFilePath, type ArtifactFile } from '#lib/api/artifacts.ts';
	import { frameUrl } from '#lib/api/client.ts';
	import { t } from '#lib/i18n/t.ts';

	// HTML (and other active content) is untrusted (spec 14 §8): it only ever runs in an iframe with
	// sandbox="allow-scripts" and never allow-same-origin, so it gets an opaque origin without access to otomo's
	// cookies, storage or DOM. The files endpoint also sends `CSP: sandbox allow-scripts`.
	// The browser loads the file from the files endpoint with the session cookie. The native apps load it from their
	// web host's frame route, which fetches it with the bearer token (D73); relative files of the page load the same way.

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();
</script>

<iframe
	class="h-[70vh] w-full rounded-md border bg-white"
	title={t('artifacts.html.frame', { path: file.path })}
	sandbox="allow-scripts"
	referrerpolicy="no-referrer"
	src={frameUrl(artifactFilePath(artifactId, version, file.path))}
	data-testid="artifact-html"
></iframe>
