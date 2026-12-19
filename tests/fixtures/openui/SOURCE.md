# OpenUI Lang conformance fixtures

`1.0/` is a copy of `spec/fixtures/1.0` from [thesysdev/openui](https://github.com/thesysdev/openui), MIT licensed (`LICENSE`), at commit `5aee5a88b91f4904e427363426b563bedc2499d1` (2026-12-19). Do not edit the files; update them by copying the folder again from a newer commit and changing the commit here.

otomo holds itself to them (spec 27 §5.3, D76): `Otomo.OpenUi.Tests` runs the `grammar`, `entry` and `errors` areas against the C# parser, and the web tests run the `streaming`, `state`, `evaluation` and `actions` areas through `OpenUiBlock`.
