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
import xml.etree.ElementTree as ET

project = ET.parse('TrailerStream/TrailerStream.csproj')
version = project.findtext('.//Version')
abi = project.find(".//PackageReference[@Include='Jellyfin.Controller']").get('Version') + '.0'
archive = Path(f'TrailerStream_{version}.zip')
with ZipFile(archive, 'w', compression=ZIP_DEFLATED) as z:
    for file in (Path('TrailerStream/bin/Release/net10.0/TrailerStream.dll'), Path('LICENSE')):
        z.writestr(ZipInfo(file.name), file.read_bytes(), compress_type=ZIP_DEFLATED)
manifest = [{
    'guid': 'e0f6240d-8016-4183-9aaa-18826419106a',
    'name': 'Trailer Stream',
    'description': 'Streams YouTube trailers through Jellyfin. Downloads external executables. YouTube terms do not permit this access.',
    'overview': 'Authenticated, on-demand trailer streams for Linux servers.',
    'owner': 'mohspread', 'category': 'General',
    'versions': [{
        'version': version, 'targetAbi': abi,
        'sourceUrl': f'https://raw.githubusercontent.com/mohspread/jellyfin-plugin-trailer-stream/main/{archive}',
        'checksum': md5(archive.read_bytes(), usedforsecurity=False).hexdigest(),
        'timestamp': datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
        'changelog': 'Initial release.'
    }]
}]
Path('manifest.json').write_text(json.dumps(manifest, indent=2) + '\n')
print(archive, manifest[0]['versions'][0]['checksum'])
PY
