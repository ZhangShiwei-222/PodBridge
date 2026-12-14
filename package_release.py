"""Create explicit-allowlist release archives without local keys or tool caches."""
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED
import argparse
from datetime import datetime

parser = argparse.ArgumentParser()
parser.add_argument('--source-only', action='store_true')
args = parser.parse_args()

ROOT = Path(__file__).resolve().parent
DIST = ROOT / 'dist'
STAMP = datetime.now().strftime('%Y%m%d')
source = set()
for pattern in ('*.cs', '*.xaml', '*.csproj', '*.md', 'LICENSE', '.gitignore', 'package_release.py'):
    source.update(path for path in ROOT.glob(pattern) if not path.name.endswith("_wpftmp.csproj"))
for directory in ('Protocol', 'Services', 'Views', 'Tests', 'driver-build/OpenAapTransport', 'driver-build/include'):
    for path in (ROOT / directory).rglob('*'):
        if path.is_file() and not {'bin', 'obj'}.intersection(path.relative_to(ROOT).parts):
            source.add(path)
for pattern in ('*.ps1', '*.md', 'LICENSE'):
    source.update((ROOT / 'driver-build').glob(pattern))
for pattern in ('*.py', '*.ps1', '*.md'):
    source.update((ROOT / 'key-tools').glob(pattern))
for name in ('intro.mp4', 'loop.mp4', 'poster.png', 'SOURCE.json'):
    source.add(ROOT / 'Assets' / 'AirPods2' / name)
source.update((ROOT / 'key-tools/winusb-package').glob('*.inf'))
source.update(ROOT / name for name in ('Assets/PodBridge.ico', 'Assets/PodBridge.png'))
source.update(ROOT / name for name in ('qa/app-icon/Icon.csproj', 'qa/app-icon/Program.cs'))
source.update(ROOT / name for name in ('qa/core-audio-read/Read.csproj', 'qa/core-audio-read/Program.cs'))
source.update(ROOT / name for name in ('qa/popup-lifecycle/Check.csproj', 'qa/popup-lifecycle/Program.cs', 'qa/ACCEPTANCE-044.md', 'qa/popup-baseline-043-verified-20261027-170907625.json', 'qa/popup-fixed-044-verified-20261027-170916540.json'))
source.add(ROOT / 'qa/ACCEPTANCE-045.md')
source.add(ROOT / 'qa/SINGLE-FILE-045.md')
source.update(ROOT / name for name in ('qa/STARTUP-046.md', 'qa/startup-option-046/Check.csproj', 'qa/startup-option-046/Program.cs'))
source.update(ROOT / name for name in ('qa/POPUP-RECOVERY-047.md', 'qa/STARTUP-048.md', 'qa/recovery-048/Check.csproj', 'qa/recovery-048/Program.cs'))
source.add(ROOT / 'qa/BOOT-DATA-049.md')
source.update(ROOT / name for name in ('qa/release-100/Check.csproj', 'qa/release-100/Program.cs', 'Installer/Setup.cs', 'Installer/Build.ps1'))
source.update((ROOT / 'Properties' / 'PublishProfiles').glob('*.pubxml'))
source.update(ROOT / name for name in ('qa/PARITY-MATRIX.md', 'qa/ACCEPTANCE-030.md', 'qa/EAR-DETECTION-031.md', 'qa/ACCEPTANCE-040.md', 'qa/ACCEPTANCE-042.md', 'qa/ACCEPTANCE-043.md', 'qa/Test-AapPreflight.ps1', 'qa/AAP-CONFIGURATION-20261027.md'))

def write_archive(path, files, base):
    with ZipFile(path, 'w', ZIP_DEFLATED) as archive:
        for file in sorted(files):
            relative = file.relative_to(base)
            assert not {'private', '.venv', 'state', '__pycache__'}.intersection(relative.parts)
            assert file.suffix.lower() not in {'.pfx', '.key', '.bin'}
            archive.write(file, relative.as_posix())
    with ZipFile(path) as archive:
        assert archive.testzip() is None
        print(f'{path.name}: {len(archive.namelist())} files; archive verified')

write_archive(DIST / f'PodBridge-{STAMP}-source.zip', source, ROOT)
runtime = [p for p in (DIST / 'PodBridge').rglob('*') if p.is_file()
           and 'qa' not in p.relative_to(DIST / 'PodBridge').parts
           and p.suffix.lower() in {'.exe', '.dll', '.json', '.md', '.txt', '.pdb', '.mp4', '.png'}
           and p.name != 'proximity-loop.mp4'
           and p.name not in {'key-import-result.json', 'probe.json', 'cli-result.json'}]
if not args.source_only:
    write_archive(DIST / f'PodBridge-{STAMP}-win-x64.zip', runtime, DIST / 'PodBridge')
