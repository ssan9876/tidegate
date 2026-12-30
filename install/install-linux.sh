#!/bin/sh
# Installs or upgrades Tidegate as a systemd service with the web console. Data in /var/lib/tidegate is kept.
set -eu
[ "$(id -u)" = 0 ] || { echo "Run this with sudo." >&2; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
[ -f "$here/server/tidegate-server" ] || { echo "Run this from the extracted package." >&2; exit 1; }

cat <<'EOF'
This will change this computer:
  - copy program files to /opt/tidegate
  - add the system user "tidegate" and the service "tidegate", which starts with the system
  - create /var/lib/tidegate, readable only by that user
It does not change the firewall.
Privacy: Tidegate contacts Microsoft's update service only when you start a sync or turn on daily sync. See PRIVACY.md.
To undo: sudo sh uninstall-linux.sh
EOF
if [ "${1:-}" != --yes ]; then
  printf 'Continue? (y/n) '
  read -r answer || answer=n
  [ "$answer" = y ] || { echo "Nothing was changed."; exit 0; }
fi

id tidegate >/dev/null 2>&1 || useradd --system --home-dir /var/lib/tidegate --shell /usr/sbin/nologin tidegate
systemctl stop tidegate 2>/dev/null || true
rm -rf /opt/tidegate/server
mkdir -p /opt/tidegate
cp -R "$here/server" /opt/tidegate/server
chown -R root:root /opt/tidegate
chmod -R u=rwX,go=rX /opt/tidegate
chmod 755 /opt/tidegate/server/tidegate-server
install -m 644 "$here/uninstall-linux.sh" "$here/LICENSE" "$here/PRIVACY.md" "$here/THIRD-PARTY.md" /opt/tidegate/
install -m 644 "$here/tidegate.service" /etc/systemd/system/tidegate.service
systemctl daemon-reload
systemctl enable --now tidegate

echo "Tidegate is running. Web console: http://127.0.0.1:8750 (this machine only)."
echo "From another computer: ssh -L 8750:127.0.0.1:8750 $(hostname), then open the same address."
if [ -f /var/lib/tidegate/initial-password.txt ]; then
  echo "First password: sudo cat /var/lib/tidegate/initial-password.txt"
fi
