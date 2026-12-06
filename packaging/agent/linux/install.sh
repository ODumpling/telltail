#!/bin/sh
# Installs or upgrades the TellTail agent as a systemd service. Run as root from the extracted package:
#   sudo ./install.sh [--url <server url>] [--api-key <key>]
# App: /opt/telltail-agent · settings: /etc/telltail-agent/agent.json (kept on upgrade; --url/--api-key fill in a new
# one) · buffer and checkpoints: /var/lib/telltail-agent (kept on upgrade).
set -eu

here=$(cd "$(dirname "$0")" && pwd)
app_dir=/opt/telltail-agent
config_dir=/etc/telltail-agent
config=$config_dir/agent.json
data_dir=/var/lib/telltail-agent
unit=/etc/systemd/system/telltail-agent.service
dropin=/etc/systemd/system/telltail-agent.service.d/data-path.conf
user=telltail-agent
url=
api_key=

while [ $# -gt 0 ]; do
  case $1 in
    --url) url=${2:?--url needs a value}; shift 2 ;;
    --api-key) api_key=${2:?--api-key needs a value}; shift 2 ;;
    *) echo "install.sh: unknown option $1" >&2; exit 2 ;;
  esac
done

[ "$(id -u)" -eq 0 ] || { echo "install.sh: run as root (sudo)" >&2; exit 1; }
[ -x "$here/app/TellTail.Agent" ] || { echo "install.sh: $here/app/TellTail.Agent not found" >&2; exit 1; }

# Written into JSON strings: backslashes and quotes are escaped; control characters (a newline...) are refused.
for value in "$url" "$api_key"; do
  case $value in
    *[[:cntrl:]]*) echo "install.sh: --url and --api-key can't contain control characters" >&2; exit 2 ;;
  esac
done
json_escape() { printf '%s' "$1" | sed 's/[\\"]/\\&/g'; }

# .NET needs ICU for globalization (package libicu*: e.g. apt install libicu74, dnf install libicu).
ldconfig -p | grep -q libicuuc || { echo "install.sh: libicu not found; install your distro's libicu package first" >&2; exit 1; }

if ! id "$user" >/dev/null 2>&1; then
  useradd --system --user-group --home-dir "$data_dir" --no-create-home \
    --shell /usr/sbin/nologin "$user"
fi
# The journal (systemd-journal) and, on Debian-style systems, /var/log (adm).
for group in systemd-journal adm; do
  if getent group "$group" >/dev/null 2>&1; then usermod -a -G "$group" "$user"; fi
done

# Upgrade: stop first so files are not replaced under a running process.
systemctl stop telltail-agent 2>/dev/null || true

rm -rf "$app_dir"
mkdir -p "$app_dir"
cp -R "$here/app/." "$app_dir/"
chown -R root:root "$app_dir"
chmod -R u=rwX,go=rX "$app_dir"
chmod 755 "$app_dir/TellTail.Agent"

# Holds the API key: readable by root and the agent only (also while it is written: umask 077).
mkdir -p "$config_dir"
chown root:"$user" "$config_dir"
chmod 750 "$config_dir"
if [ ! -f "$config" ]; then
  # Filled in literally (no regex or & replacement rules).
  (umask 077; AGENT_URL=$(json_escape "$url") AGENT_KEY=$(json_escape "$api_key") awk '
    function fill(name, value,   at, empty) {
      empty = "\"" name "\": \"\""
      at = index($0, empty)
      if (at) $0 = substr($0, 1, at - 1) "\"" name "\": \"" value "\"" substr($0, at + length(empty))
    }
    { fill("Url", ENVIRON["AGENT_URL"]); fill("ApiKey", ENVIRON["AGENT_KEY"]); print }
  ' "$here/agent.json" > "$config")
elif [ -n "$url$api_key" ]; then
  echo "install.sh: $config exists and was kept; --url and --api-key only fill in a new one" >&2
fi
for file in "$config" "$config_dir/agent.env"; do
  if [ -f "$file" ]; then
    chown root:"$user" "$file"
    chmod 640 "$file"
  fi
done

install -m 0644 "$here/telltail-agent.service" "$unit"
# The data folder is set in agent.json (so --check finds it too). A kept agent.json without it gets it from a drop-in.
if grep -q '"DataPath"' "$config"; then
  rm -f "$dropin"
  rmdir "$(dirname "$dropin")" 2>/dev/null || true
else
  mkdir -p "$(dirname "$dropin")"
  chmod 755 "$(dirname "$dropin")"
  printf '[Service]\nEnvironment=Agent__DataPath=%s\n' "$data_dir" > "$dropin"
  chmod 644 "$dropin"
  echo "install.sh: $config has no Agent.DataPath; add \"DataPath\": \"$data_dir\" to its Agent section (until then the service gets it from $dropin, and --check needs --Agent:DataPath=$data_dir)" >&2
fi
systemctl daemon-reload
systemctl enable telltail-agent

if ! grep -q '"Url": "[^"]' "$config" && ! grep -qs '^Agent__Server__Url=.' "$config_dir/agent.env"; then
  echo "Installed. Set Agent.Server.Url (and ApiKey) in $config, then: sudo systemctl start telltail-agent"
  exit 0
fi

systemctl restart telltail-agent
sleep 2
systemctl is-active --quiet telltail-agent || { echo "install.sh: telltail-agent failed to start; see journalctl -u telltail-agent" >&2; exit 1; }
echo "TellTail agent is running (status: systemctl status telltail-agent; check: sudo -u $user $app_dir/TellTail.Agent --config $config --check)"
