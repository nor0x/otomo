#!/usr/bin/env python3
"""Builds the gallery fixture for e2e test 45 (spec 26 HD-13): served by DirectoryHomePackFetcher as
https://gallery.test/index.json, https://gallery.test/packs/... and https://cdn.gallery.test/... Run it again after
changing the pack; the zip is deterministic, so the index's sha256 only changes with the content."""
import hashlib, json, os, struct, zipfile, zlib

here = os.path.dirname(os.path.abspath(__file__))

def png(w, h, top, bottom):
    rows = b''
    for y in range(h):
        t = y / (h - 1)
        c = bytes(round(a + (b - a) * t) for a, b in zip(top, bottom))
        rows += b'\0' + c * w
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    return b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 2, 0, 0, 0)) \
        + chunk(b'IDAT', zlib.compress(rows, 9)) + chunk(b'IEND', b'')

preview = png(320, 180, (11, 29, 42), (51, 255, 204))
files = {
    'pack.json': json.dumps({
        'schema': 'otomo.pack/v1', 'name': 'aurora', 'title': 'Aurora', 'version': '1.0.0',
        'description': 'Northern lights over the room.', 'author': {'id': 'e2e-gallery', 'name': 'Gallery fixture'},
        'homeApi': 1, 'license': 'MIT',
        'themes': [{'name': 'aurora', 'file': 'themes/aurora.json'}],
        'designs': [{'name': 'wall', 'title': 'Aurora wall', 'file': 'designs/wall.json', 'preview': 'previews/wall.png'}],
    }, indent=2),
    'themes/aurora.json': json.dumps({'title': 'Aurora', 'scheme': 'dark', 'tokens': {'primary': '#33ffcc'}}, indent=2),
    'designs/wall.json': json.dumps({'title': 'Aurora wall', 'theme': 'aurora', 'layout': {'kind': 'grid', 'blocks': [
        {'id': 'room', 'type': 'room', 'x': 0, 'y': 0, 'w': 12, 'h': 4}]}}, indent=2),
    'previews/wall.png': preview,
}
os.makedirs(os.path.join(here, 'gallery.test', 'packs'), exist_ok=True)
os.makedirs(os.path.join(here, 'cdn.gallery.test'), exist_ok=True)
zip_path = os.path.join(here, 'gallery.test', 'packs', 'aurora-1.0.0.otomo-pack.zip')
with zipfile.ZipFile(zip_path, 'w', zipfile.ZIP_DEFLATED) as z:
    for name in sorted(files):
        info = zipfile.ZipInfo(name, (2026, 1, 1, 0, 0, 0))
        info.compress_type = zipfile.ZIP_DEFLATED
        data = files[name]
        z.writestr(info, data.encode() if isinstance(data, str) else data)
with open(os.path.join(here, 'cdn.gallery.test', 'aurora-wall.png'), 'wb') as f:
    f.write(preview)
sha = hashlib.sha256(open(zip_path, 'rb').read()).hexdigest()
index = {
    'schema': 'otomo.gallery/v1', 'title': 'E2E gallery',
    'packs': [
        {'key': 'e2e-gallery/aurora', 'title': 'Aurora', 'version': '1.0.0', 'description': 'Northern lights over the room.',
         'author': {'id': 'e2e-gallery', 'name': 'Gallery fixture'}, 'tags': ['dark', 'calm'], 'homeApi': 1,
         'url': 'https://gallery.test/packs/aurora-1.0.0.otomo-pack.zip', 'sha256': sha,
         'previews': ['https://cdn.gallery.test/aurora-wall.png'], 'designs': ['Aurora wall'], 'blocks': [],
         'updatedAt': '2026-12-01T00:00:00Z'},
        {'key': 'e2e-gallery/future', 'title': 'From the future', 'version': '3.0.0', 'description': 'Needs a newer otomo.',
         'author': {'id': 'e2e-gallery'}, 'tags': ['light'], 'homeApi': 99,
         'url': 'https://gallery.test/packs/future.otomo-pack.zip', 'sha256': '0' * 64, 'previews': [], 'designs': ['Later']},
    ],
}
with open(os.path.join(here, 'gallery.test', 'index.json'), 'w') as f:
    json.dump(index, f, indent=2)
    f.write('\n')
