#!/bin/sh
# Removes the TellTail agent service and app. Its buffer and checkpoints (/var/lib/telltail-agent) and settings
# (/etc/telltail-agent) are kept unless --purge is given:
#   sudo ./uninstall.sh [--purge]
set -eu

[ "$(id -u)" -eq 0 ] || { echo "uninstall.sh: run as root (sudo)" >&2; exit 1; }

systemctl disable --now telltail-agent 2>/dev/null || true
rm -f /etc/systemd/system/telltail-agent.service /etc/systemd/system/telltail-agent.service.d/data-path.conf
rmdir /etc/systemd/system/telltail-agent.service.d 2>/dev/null || true
systemctl daemon-reload
rm -rf /opt/telltail-agent

if [ "${1:-}" = "--purge" ]; then
  rm -rf /var/lib/telltail-agent /etc/telltail-agent
  if id telltail-agent >/dev/null 2>&1; then userdel telltail-agent; fi
  echo "TellTail agent removed, including its buffer, checkpoints and settings."
else
  echo "TellTail agent removed. Kept: /var/lib/telltail-agent and /etc/telltail-agent (remove with --purge)."
fi
