#!/bin/bash
# Baut autocomp-server_amd64.deb aus einem linux-x64-Publish (läuft im Release-Workflow).
# Aufruf: packaging/debian/build-deb.sh VERSION PUBLISH_ORDNER
set -euo pipefail
VERSION=$1
PUB=$2
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(mktemp -d)

install -d "$ROOT/DEBIAN" "$ROOT/usr/lib/autocomp" "$ROOT/usr/sbin" "$ROOT/lib/systemd/system" "$ROOT/etc/sudoers.d"
cp -r "$PUB"/. "$ROOT/usr/lib/autocomp/"
rm -f "$ROOT"/usr/lib/autocomp/*.pdb
chmod 755 "$ROOT/usr/lib/autocomp/AutoComp.Server"
install -m 755 "$HERE/autocomp-update" "$ROOT/usr/lib/autocomp/"
install -m 755 "$HERE/autocomp-admin" "$HERE/autocomp-freigabe" "$ROOT/usr/sbin/"
install -m 644 "$HERE/autocomp.service" "$ROOT/lib/systemd/system/"
install -m 440 "$HERE/sudoers" "$ROOT/etc/sudoers.d/autocomp"
visudo -cf "$ROOT/etc/sudoers.d/autocomp"
install -m 755 "$HERE/postinst" "$HERE/prerm" "$HERE/postrm" "$ROOT/DEBIAN/"
SIZE=$(du -sk "$ROOT" | cut -f1)
sed -e "s/@VERSION@/$VERSION/" -e "s/@SIZE@/$SIZE/" "$HERE/control" > "$ROOT/DEBIAN/control"

dpkg-deb --build --root-owner-group "$ROOT" autocomp-server_amd64.deb
