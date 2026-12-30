#!/bin/sh
# Removes the service and program files. Data in /var/lib/tidegate is kept, unless you pass --delete-data.
set -eu
[ "$(id -u)" = 0 ] || { echo "Run this with sudo." >&2; exit 1; }
systemctl disable --now tidegate 2>/dev/null || true
rm -f /etc/systemd/system/tidegate.service
systemctl daemon-reload
rm -rf /opt/tidegate
if [ "${1:-}" = --delete-data ]; then
  rm -rf /var/lib/tidegate
  if id tidegate >/dev/null 2>&1; then userdel tidegate; fi
  echo "Removed, including all data."
else
  echo "Removed. Your data is still in /var/lib/tidegate. To delete it too: sudo rm -rf /var/lib/tidegate && sudo userdel tidegate"
fi
