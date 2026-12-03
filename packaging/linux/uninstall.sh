#!/bin/sh
# Removes the TellTail service and app. Data in /var/lib/telltail is kept unless --purge is given:
#   sudo ./uninstall.sh [--purge]
set -eu

[ "$(id -u)" -eq 0 ] || { echo "uninstall.sh: run as root (sudo)" >&2; exit 1; }

systemctl disable --now telltail 2>/dev/null || true
rm -f /etc/systemd/system/telltail.service
systemctl daemon-reload
rm -rf /opt/telltail

if [ "${1:-}" = "--purge" ]; then
  rm -rf /var/lib/telltail /etc/telltail
  if id telltail >/dev/null 2>&1; then userdel telltail; fi
  echo "TellTail removed, including data."
else
  echo "TellTail removed. Data kept in /var/lib/telltail (remove with --purge)."
fi
