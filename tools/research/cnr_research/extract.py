"""Copy libil2cpp.so and global-metadata.dat out of the player's game copy (CNR_XAPK)."""
import io
import os
import zipfile

from . import paths

LIB = 'lib/arm64-v8a/libil2cpp.so'
META = 'assets/bin/Data/Managed/Metadata/global-metadata.dat'


def _apks(source):
    if os.path.isdir(source):
        for n in sorted(os.listdir(source)):
            if n.endswith('.apk'):
                yield n, open(os.path.join(source, n), 'rb').read()
    elif source.endswith('.apk'):
        yield os.path.basename(source), open(source, 'rb').read()
    else:
        with zipfile.ZipFile(source) as z:
            for n in z.namelist():
                if n.endswith('.apk') and '/' not in n:
                    yield n, z.read(n)


def run(_args):
    source = paths.env('CNR_XAPK', 'your copy of the game (.xapk, or a folder with base.apk + split_config.arm64_v8a.apk)')
    os.makedirs(paths.GAME, exist_ok=True)
    found = set()
    for name, data in _apks(source):
        with zipfile.ZipFile(io.BytesIO(data)) as apk:
            for entry, dest in ((LIB, paths.LIBIL2CPP), (META, paths.METADATA)):
                if entry in apk.namelist():
                    with open(dest, 'wb') as f:
                        f.write(apk.read(entry))
                    found.add(entry)
                    print(f'{name}: {entry} -> {dest}')
    missing = {LIB, META} - found
    if missing:
        raise SystemExit(f'not found in {source}: {", ".join(sorted(missing))}')
