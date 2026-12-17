# avatomo (vendored)

avatomo is the owner's library of reproducible, blobby, living SVG avatars (spec 23, D64). It is
not published to npm yet, so otomo carries a copy.

|         |                                                                                                                    |
| ------- | ------------------------------------------------------------------------------------------------------------------ |
| Version | 0.1.0                                                                                                              |
| Source  | the avatomo project (the owner's own; not public yet)                                                              |
| License | MIT, as the header of `avatomo.js` says                                                                            |
| Files   | `avatomo.js` (byte-identical copy, never edited here), `avatomo.d.ts` (types for the API otomo uses, written here) |

## Updating

```bash
scripts/vendor-avatomo.sh <path-to-avatomo>
```

The script copies `avatomo.js` (and the project's `LICENSE`, when it has one) unchanged. Then update the version in this
file and in `avatomo.d.ts`, and run `npm --prefix web test`: the five-seed snapshot in `src/lib/avatars/avatomo.spec.ts`
fails when a face changed. A changed face is a changed identity, so an update that changes the snapshot needs a new
decision entry in `docs/decisions.md`.

Only `src/lib/avatars/avatomo.ts` imports `avatomo.js`.
