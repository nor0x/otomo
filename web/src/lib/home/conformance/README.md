# Template conformance fixtures (spec 26 HD-07)

Each `<name>.liquid` is rendered with `data.json` (home data) and `options.json` (design options) by liquidjs in the
SPA (`template-conformance.svelte.spec.ts`) and by Fluid on the server (`HomeTemplateConformanceTests`). Both parse the
output as HTML, serialize it again and compare it with `<name>.html`, so the two engines render the same page.
`relative_time` and `status_label` use the server's stand-ins (`a while ago`, `WaitingForInput` → `Waiting`).
