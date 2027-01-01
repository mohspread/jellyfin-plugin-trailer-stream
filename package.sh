#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
dotnet build TrailerStream -c Release
python3 - <<'PY'
from pathlib import Path
from datetime import datetime, timezone
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED
from hashlib import md5
import json
import subprocess

manifest_path = Path('manifest.json')
manifest = json.loads(manifest_path.read_text())
versions = {entry['version']: entry for entry in manifest[0]['versions']}
for framework in ('net9.0', 'net10.0'):
    properties = json.loads(subprocess.check_output([
        'dotnet', 'msbuild', 'TrailerStream', f'-p:TargetFramework={framework}',
        '-getProperty:Version', '-getProperty:JellyfinVersion'
    ]))['Properties']
    version = properties['Version']
    if version in versions:
        # Installed servers rely on the published checksum: raise the version instead of replacing a release.
        print(version, 'already published, unchanged')
        continue
    archive = Path(f'TrailerStream_{version}.zip')
    with ZipFile(archive, 'w', compression=ZIP_DEFLATED) as z:
        for file in (Path(f'TrailerStream/bin/Release/{framework}/TrailerStream.dll'), Path('LICENSE')):
            z.writestr(ZipInfo(file.name), file.read_bytes(), compress_type=ZIP_DEFLATED)
    versions[version] = {
        'version': version, 'targetAbi': properties['JellyfinVersion'] + '.0',
        'sourceUrl': f'https://raw.githubusercontent.com/mohspread/jellyfin-plugin-trailer-stream/main/{archive}',
        'checksum': md5(archive.read_bytes(), usedforsecurity=False).hexdigest(),
        'timestamp': datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
        'changelog': f"For Jellyfin {properties['JellyfinVersion']} and later."
    }
    print(archive, versions[version]['checksum'])
manifest[0]['versions'] = sorted(
    versions.values(), key=lambda entry: tuple(map(int, entry['version'].split('.'))), reverse=True)
manifest_path.write_text(json.dumps(manifest, indent=2) + '\n')
PY
