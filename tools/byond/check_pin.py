#!/usr/bin/env python3
"""Keep the launcher's embedded BYOND pin in step with the servers.

The launcher embeds tools/byond/version.json at build time, so an installed
launcher only learns a new pin from a new launcher release. Two checks:

  --servers URL_OR_PATH  the pin must equal the game's canonical pin
                         (Civ13/Civ13 tools/byond/version.json by default).
  --base GIT_REF         if the pin changed since GIT_REF, the launcher version
                         must change too, so the new pin ships in a release.
"""
import argparse
import json
import subprocess
import sys
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PIN = 'tools/byond/version.json'
LAUNCHER = 'tools/opendream-client/native/version.json'
CSPROJ = 'tools/opendream-client/native/Civ13.Launcher.csproj'
SERVERS = 'https://raw.githubusercontent.com/Civ13/Civ13/master/tools/byond/version.json'


def read_source(source):
    if source.startswith('https://'):
        request = urllib.request.Request(source, headers={'User-Agent': 'byond-server-manager-pin-check/1.0'})
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.loads(response.read().decode('utf-8'))
    return json.loads(Path(source).read_text(encoding='utf-8'))


def at_ref(ref, path, root=ROOT):
    result = subprocess.run(['git', '-C', str(root), 'show', f'{ref}:{path}'],
                            capture_output=True, text=True)
    return json.loads(result.stdout) if result.returncode == 0 else None


def check_servers(local, servers):
    if local == servers:
        return []
    return [f'{PIN} pins BYOND {local.get("version")} but the servers pin {servers.get("version")}; '
            f'copy Civ13/Civ13 {PIN} here and bump the launcher version so it ships.']


def check_release(pin_now, pin_base, launcher_now, launcher_base):
    if pin_base is None or pin_now == pin_base:
        return []
    if launcher_base is not None and launcher_now.get('version') == launcher_base.get('version'):
        return [f'{PIN} changed (BYOND {pin_base.get("version")} -> {pin_now.get("version")}) but the launcher '
                f'version is still {launcher_now.get("version")}. Installed launchers only get the new pin from a '
                f'new release: bump {LAUNCHER} and the <Version> in {CSPROJ}.']
    return []


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--servers', help=f'canonical pin to match (default {SERVERS})', nargs='?', const=SERVERS)
    parser.add_argument('--base', help='git ref to compare against for the release-bump rule')
    args = parser.parse_args(argv)
    local = json.loads((ROOT / PIN).read_text(encoding='utf-8'))
    problems = []
    if args.servers:
        problems += check_servers(local, read_source(args.servers))
    if args.base:
        launcher = json.loads((ROOT / LAUNCHER).read_text(encoding='utf-8'))
        problems += check_release(local, at_ref(args.base, PIN), launcher, at_ref(args.base, LAUNCHER))
    for problem in problems:
        print(f'::error file={PIN}::{problem}')
    if not problems:
        print(f'BYOND pin {local.get("version")} is in step.')
    return 1 if problems else 0


if __name__ == '__main__':
    sys.exit(main())
