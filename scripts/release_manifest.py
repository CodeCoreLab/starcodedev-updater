#!/usr/bin/env python3
import argparse
import hashlib
import json
from pathlib import Path
import re

p = argparse.ArgumentParser()
p.add_argument('--tool-id', required=True)
p.add_argument('--repository', required=True)
p.add_argument('--version', required=True)
p.add_argument('--asset-prefix', required=True)
p.add_argument('--directory', type=Path, required=True)
p.add_argument('--tag')
p.add_argument('--release-tag', dest='channel_tag', help='Fixed channel release tag for multi-variant repos (e.g. pmvault-browser)')
a = p.parse_args()
if not re.fullmatch(r'\d+\.\d+\.\d+', a.version):
    raise SystemExit('invalid version')
setup = a.directory / f'{a.asset_prefix}-{a.version}-setup.exe'
if not setup.is_file():
    raise SystemExit(f'missing installer: {setup}')
m = {
    'schema': 1,
    'tool_id': a.tool_id,
    'version': a.version,
    'asset': setup.name,
    'sha256': hashlib.sha256(setup.read_bytes()).hexdigest(),
    'size': setup.stat().st_size,
    'repository': a.repository,
    'tag': a.channel_tag or a.tag or f'v{a.version}',
}
(a.directory / 'update.json').write_text(json.dumps(m, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
print(json.dumps(m, ensure_ascii=False))
