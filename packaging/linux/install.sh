#!/bin/sh
# Installs or upgrades TellTail as a systemd service. Run as root from the extracted package:
#   sudo ./install.sh
# App: /opt/telltail · data: /var/lib/telltail (kept on upgrade) · overrides: /etc/telltail/telltail.env
set -eu

here=$(cd "$(dirname "$0")" && pwd)
app_dir=/opt/telltail
unit=/etc/systemd/system/telltail.service

[ "$(id -u)" -eq 0 ] || { echo "install.sh: run as root (sudo)" >&2; exit 1; }
[ -x "$here/app/TellTail.Server" ] || { echo "install.sh: $here/app/TellTail.Server not found" >&2; exit 1; }

# .NET needs ICU for globalization (package libicu*: e.g. apt install libicu74, dnf install libicu).
ldconfig -p | grep -q libicuuc || { echo "install.sh: libicu not found; install your distro's libicu package first" >&2; exit 1; }

if ! id telltail >/dev/null 2>&1; then
  useradd --system --user-group --home-dir /var/lib/telltail --no-create-home \
    --shell /usr/sbin/nologin telltail
fi

# Upgrade: stop first so files are not replaced under a running process.
systemctl stop telltail 2>/dev/null || true

rm -rf "$app_dir"
mkdir -p "$app_dir"
cp -R "$here/app/." "$app_dir/"
chown -R root:root "$app_dir"
chmod -R u=rwX,go=rX "$app_dir"
chmod 755 "$app_dir/TellTail.Server"

mkdir -p /etc/telltail
[ -f /etc/telltail/telltail.env ] || cat > /etc/telltail/telltail.env <<'ENV'
# TellTail settings (KEY=value, section separator "__"). Restart after editing:
#   systemctl restart telltail
# ASPNETCORE_HTTP_PORTS=5341
ENV

chmod 600 /etc/telltail/telltail.env

install -m 0644 "$here/telltail.service" "$unit"
systemctl daemon-reload
systemctl enable --now telltail
systemctl is-active --quiet telltail || { echo "install.sh: telltail failed to start; see journalctl -u telltail" >&2; exit 1; }

echo "TellTail is running: http://localhost:5341 (status: systemctl status telltail)"
