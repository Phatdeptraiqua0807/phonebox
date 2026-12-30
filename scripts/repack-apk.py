"""Repackage PhoneBox-base.apk with the latest android/app/src/main/assets/www files.

Preserves original compression methods for all non-www entries (keeping resources.arsc,
native libs, and pre-compressed assets uncompressed for Android 11+ zipalign/mmap rules),
strips old JAR signature files in META-INF/, and writes the updated www/ tree.
"""
import argparse
import pathlib
import zipfile

STORED_EXTS = {'.png', '.jpg', '.jpeg', '.webp', '.gif', '.woff2', '.mp3', '.ogg', '.wav', '.ttf', '.otf'}
SIG_EXTS = {'.sf', '.rsa', '.dsa', '.ec'}


def is_old_signature(name: str) -> bool:
    upper = name.upper()
    if upper == 'META-INF/MANIFEST.MF':
        return True
    if upper.startswith('META-INF/') and '/' not in name[9:]:
        return pathlib.Path(name).suffix.lower() in SIG_EXTS
    return False


def repack(base_apk: pathlib.Path, www_dir: pathlib.Path, out_apk: pathlib.Path) -> tuple[int, int]:
    out_apk.parent.mkdir(parents=True, exist_ok=True)
    kept = 0
    www_written = 0

    with zipfile.ZipFile(base_apk, 'r') as zin, zipfile.ZipFile(out_apk, 'w') as zout:
        for info in zin.infolist():
            name = info.filename
            if is_old_signature(name):
                continue
            if name.startswith('assets/www/'):
                continue
            data = zin.read(name)
            new_info = zipfile.ZipInfo(name, date_time=info.date_time)
            new_info.compress_type = info.compress_type
            new_info.external_attr = info.external_attr
            if info.compress_type == zipfile.ZIP_DEFLATED:
                zout.writestr(new_info, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
            else:
                zout.writestr(new_info, data, compress_type=zipfile.ZIP_STORED)
            kept += 1

        for path in sorted(p for p in www_dir.rglob('*') if p.is_file()):
            rel = path.relative_to(www_dir).as_posix()
            arcname = f'assets/www/{rel}'
            comp = zipfile.ZIP_STORED if path.suffix.lower() in STORED_EXTS else zipfile.ZIP_DEFLATED
            data = path.read_bytes()
            zi = zipfile.ZipInfo(arcname, date_time=(2026, 1, 1, 0, 0, 0))
            zi.compress_type = comp
            if comp == zipfile.ZIP_DEFLATED:
                zout.writestr(zi, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
            else:
                zout.writestr(zi, data, compress_type=zipfile.ZIP_STORED)
            www_written += 1

    return kept, www_written


def main() -> None:
    parser = argparse.ArgumentParser(description='Repackage PhoneBox APK with updated assets/www.')
    parser.add_argument('--base', required=True, type=pathlib.Path)
    parser.add_argument('--www', required=True, type=pathlib.Path)
    parser.add_argument('--out', required=True, type=pathlib.Path)
    args = parser.parse_args()
    kept, www_count = repack(args.base, args.www, args.out)
    print(f'Repacked OK: {kept} base entries + {www_count} assets/www files -> {args.out}')


if __name__ == '__main__':
    main()
