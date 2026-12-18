# Browser fixture pages

Local pages for the browser tests (spec 10 §10): `otomo-browser`'s node tests (`sandbox/browser/test/`) serve this
folder from a local HTTP server. `snapshots/` holds the golden accessibility snapshots of the representative pages
(form, table, SPA); run the tests with `UPDATE_GOLDEN=1` to rewrite them after an intended change.
