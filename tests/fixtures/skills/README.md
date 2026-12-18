Skill fixtures (spec 12 §10). `pdf-report` is valid (an executable script and a reference file); `bad-frontmatter` and
`wrong-name` are invalid. `traversal.zip` (a `../evil.sh` entry) and `symlink.zip` (a symlink entry) are made by
`make-zips.py` and must be rejected; `make-zips.py` also writes `pdf-report.zip` (the web e2e test imports it).
