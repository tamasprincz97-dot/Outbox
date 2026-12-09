#!/usr/bin/env bash
# One-time bootstrap of a fresh WSL2 Ubuntu 24.04 distro for run-quiet-session.ps1. Run it from a clone on the Linux
# file system (under the home directory, not /mnt/c). Safe to run again: done items are left alone.
#   bash benchmarks/Outbox.EndToEnd/setup-wsl.sh          prints the state of each item and what --yes would do
#   bash benchmarks/Outbox.EndToEnd/setup-wsl.sh --yes    does it
# .wslconfig (memory, processors, networking of the WSL virtual machine) lives on the Windows side; this script leaves it alone.
set -euo pipefail

apply=0
case "${1:-}" in
  --yes) apply=1 ;;
  "") ;;
  *) echo "usage: setup-wsl.sh [--yes]" >&2; exit 2 ;;
esac

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
user="${USER:-$(id -un)}"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"

item() { printf '\n== %s\n' "$1"; }
now() { echo "   now:   $1"; }
todo() { if [ "$apply" = 1 ]; then echo "   doing: $1"; else echo "   would: $1"; fi; }
# Every sudo call says what it is for first.
as_root() { echo "   sudo:  $1"; shift; sudo "$@"; }
installed() { dpkg-query -W -f='${Status}' "$1" 2> /dev/null | grep -q 'install ok installed'; }

# ini_get FILE SECTION KEY prints the value; ini_set FILE SECTION KEY VALUE prints the file with the key set, changing
# only that line (or adding it to its section, or adding the section at the end).
ini_get() {
  [ -f "$1" ] || return 0
  awk -v sec="$2" -v key="$3" '
    { line = $0; gsub(/^[ \t]+|[ \t]+$/, "", line) }
    line ~ /^\[.*\]$/ { cur = substr(line, 2, length(line) - 2); next }
    cur == sec && index(line, "=") {
      k = substr(line, 1, index(line, "=") - 1); v = substr(line, index(line, "=") + 1)
      gsub(/[ \t]/, "", k); gsub(/^[ \t]+|[ \t]+$/, "", v)
      if (k == key) val = v
    }
    END { print val }' "$1"
}
ini_set() {
  awk -v sec="$2" -v key="$3" -v val="$4" '
    function flush() { if (cur == sec && !done) { print key "=" val; done = 1 } }
    { line = $0; gsub(/^[ \t]+|[ \t]+$/, "", line) }
    line ~ /^\[.*\]$/ { flush(); cur = substr(line, 2, length(line) - 2); print; next }
    cur == sec && index(line, "=") {
      k = substr(line, 1, index(line, "=") - 1); gsub(/[ \t]/, "", k)
      if (k == key) { if (!done) print key "=" val; done = 1; next }
    }
    { print }
    END { flush(); if (!done) { print ""; print "[" sec "]"; print key "=" val } }' "$1"
}

item "Where this runs"
if ! grep -qi microsoft /proc/sys/kernel/osrelease 2> /dev/null; then
  echo "   This is not WSL. The script is for a WSL2 distro only." >&2; exit 1
fi
for path in "$repo" "$PWD"; do
  case "$path" in /mnt/*)
    echo "   $path is on the Windows file system. Clone the repository under $HOME and run the script from there." >&2
    exit 1 ;;
  esac
done
now "WSL, repository $repo, $(. /etc/os-release && echo "$PRETTY_NAME")"
[ "$(. /etc/os-release && echo "${VERSION_ID:-}")" = 24.04 ] || echo "   note:  written for Ubuntu 24.04; other releases are untested"
systemd_up=0; if [ -d /run/systemd/system ]; then systemd_up=1; fi

item "/etc/wsl.conf: [boot] systemd=true, [interop] appendWindowsPath=false"
systemd_value="$(ini_get /etc/wsl.conf boot systemd)"
path_value="$(ini_get /etc/wsl.conf interop appendWindowsPath)"
now "systemd=${systemd_value:-unset}, appendWindowsPath=${path_value:-unset}, systemd running: $([ "$systemd_up" = 1 ] && echo yes || echo no)"
if [ "$systemd_value" = true ] && [ "$path_value" = false ]; then
  echo "   ok"
else
  backup="/etc/wsl.conf.bak-$(date +%Y%m%dT%H%M%S)"
  todo "back up /etc/wsl.conf to $backup and set the two keys, leaving the rest of the file as it is"
  if [ "$apply" = 1 ]; then
    work="$(mktemp -d)"
    source_file=/etc/wsl.conf; [ -f "$source_file" ] || source_file=/dev/null
    ini_set "$source_file" boot systemd true > "$work/step1"
    ini_set "$work/step1" interop appendWindowsPath false > "$work/wsl.conf"
    if [ -f /etc/wsl.conf ]; then as_root "back up /etc/wsl.conf" cp -p /etc/wsl.conf "$backup"; fi
    as_root "write /etc/wsl.conf" install -m 644 "$work/wsl.conf" /etc/wsl.conf
    rm -rf "$work"
    echo "   /etc/wsl.conf changed. In Windows run: wsl --shutdown. Then open the distro again and run this script again."
  fi
fi
if [ "$systemd_up" = 0 ]; then
  echo "   systemd is not running in this distro, so Docker and the timers below cannot be set up yet."
  if [ "$apply" = 1 ]; then exit 0; fi
fi

item "Base packages: ca-certificates curl git libicu74"
missing=""
for package in ca-certificates curl git libicu74; do installed "$package" || missing="$missing $package"; done
if [ -z "$missing" ]; then echo "   ok"; else
  now "missing:$missing"
  todo "apt-get install$missing"
  if [ "$apply" = 1 ]; then
    as_root "refresh the package lists" apt-get update
    # shellcheck disable=SC2086
    as_root "install$missing" apt-get install -y $missing
  fi
fi

item "Docker Engine and the compose plugin from Docker's apt repository"
docker_path="$(command -v docker || true)"
if [ -n "$docker_path" ] && readlink -f "$docker_path" | grep -q '^/mnt/'; then
  echo "   $docker_path is Docker Desktop's WSL integration. Turn the integration off for this distro in Docker Desktop" >&2
  echo "   (Settings, Resources, WSL integration), then run this script again." >&2
  exit 1
fi
if installed docker-ce && installed docker-compose-plugin; then
  now "$(docker --version 2> /dev/null || echo 'docker-ce installed'); service $(systemctl is-active docker 2> /dev/null || true)"
else
  now "not installed"
  todo "add https://download.docker.com/linux/ubuntu with its signing key, install docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin"
  if [ "$apply" = 1 ]; then
    for old in docker.io docker-doc docker-compose docker-compose-v2 podman-docker containerd runc; do
      if installed "$old"; then as_root "remove $old, which conflicts with Docker's packages" apt-get remove -y "$old"; fi
    done
    as_root "create the apt key directory" install -m 0755 -d /etc/apt/keyrings
    as_root "save Docker's signing key" curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
    as_root "make the key readable to apt" chmod a+r /etc/apt/keyrings/docker.asc
    codename="$(. /etc/os-release && echo "${UBUNTU_CODENAME:-$VERSION_CODENAME}")"
    list="$(mktemp)"
    echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $codename stable" > "$list"
    as_root "add Docker's apt repository" install -m 644 "$list" /etc/apt/sources.list.d/docker.list
    rm -f "$list"
    as_root "refresh the package lists" apt-get update
    as_root "install Docker Engine" apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
  fi
fi
if [ "$systemd_up" = 1 ] && [ "$(systemctl is-enabled docker 2> /dev/null || true)" != enabled ]; then
  todo "enable and start the docker service"
  if [ "$apply" = 1 ] && installed docker-ce; then as_root "enable and start the docker service" systemctl enable --now docker; fi
fi
if id -nG "$user" | grep -qw docker; then
  now "$user is in the docker group"
  id -nG | grep -qw docker || echo "   note:  this shell predates the group change: close the distro (in Windows: wsl --terminate <distro>) and open it again"
else
  todo "add $user to the docker group (takes effect at the next login)"
  if [ "$apply" = 1 ] && getent group docker > /dev/null; then
    as_root "add $user to the docker group" usermod -aG docker "$user"
  fi
fi

item ".NET SDK"
if [ -f "$repo/global.json" ]; then
  want="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$repo/global.json" | head -n 1)"
  pattern="^${want//./\\.} "
  wanted="SDK $want from global.json"
else
  want=""; pattern='^10\.0\.'
  wanted="an SDK of channel 10.0 (no global.json; the projects target net10.0 and CI uses 10.0.x)"
fi
sdks="$(dotnet --list-sdks 2> /dev/null || true)"
if printf '%s\n' "$sdks" | grep -q "$pattern"; then
  now "$(printf '%s\n' "$sdks" | grep "$pattern" | tail -n 1) at $(command -v dotnet)"
else
  now "missing $wanted; installed: ${sdks:-none}"
  candidate="$(apt-cache policy dotnet-sdk-10.0 2> /dev/null | awk '/Candidate:/ { print $2 }')"
  if [ -z "$want" ] && [ -n "$candidate" ] && [ "$candidate" != "(none)" ]; then
    todo "apt-get install dotnet-sdk-10.0 ($candidate from the Ubuntu archive)"
    if [ "$apply" = 1 ]; then as_root "install the .NET 10 SDK" apt-get install -y dotnet-sdk-10.0; fi
  else
    todo "download https://dot.net/v1/dotnet-install.sh to a file and install $wanted to $HOME/.dotnet"
    if [ "$apply" = 1 ]; then
      installer="$(mktemp -d)/dotnet-install.sh"
      curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$installer"
      if [ -n "$want" ]; then
        bash "$installer" --jsonfile "$repo/global.json" --install-dir "$HOME/.dotnet"
      else
        bash "$installer" --channel 10.0 --install-dir "$HOME/.dotnet"
      fi
      rm -f "$installer"
    fi
  fi
fi
echo "   add to ~/.bashrc if missing:"
if [ -x "$HOME/.dotnet/dotnet" ]; then
  echo "     export DOTNET_ROOT=\"\$HOME/.dotnet\"; export PATH=\"\$HOME/.dotnet:\$HOME/.dotnet/tools:\$PATH\""
else
  echo "     export PATH=\"\$HOME/.dotnet/tools:\$PATH\""
fi

item "PowerShell 7 as a .NET global tool"
if [ -x "$HOME/.dotnet/tools/pwsh" ]; then
  now "$("$HOME/.dotnet/tools/pwsh" -NoProfile -Command '$PSVersionTable.PSVersion.ToString()' 2> /dev/null || echo installed)"
else
  now "not installed"
  # Pinned to a 7.6 release, which runs on .NET 10; the newest PowerShell may need a newer runtime than the SDK above.
  # The pin applies to a new install only: an installed PowerShell is reported above and left as it is.
  todo "dotnet tool install -g PowerShell --version 7.6.10 (PowerShell 7.6 runs on .NET 10)"
  if [ "$apply" = 1 ]; then dotnet tool install -g PowerShell --version 7.6.10; fi
fi

item "Timers that can fire during a four-hour session"
units="apt-daily.timer apt-daily-upgrade.timer man-db.timer fstrim.timer snapd.service snapd.socket"
disabled=""
for unit in $units; do
  state="$(systemctl is-enabled "$unit" 2> /dev/null || true)"
  if [ -z "$state" ] || [ "$state" = not-found ]; then continue; fi
  case "$state" in
    disabled|masked) now "$unit $state"; disabled="$disabled $unit" ;;
    *)
      now "$unit $state"
      todo "disable and stop $unit"
      if [ "$apply" = 1 ]; then
        as_root "disable and stop $unit for the benchmark sessions" systemctl disable --now "$unit"
        disabled="$disabled $unit"
      fi ;;
  esac
done
if [ -n "$disabled" ]; then echo "   to enable them again: sudo systemctl enable --now$disabled"; fi

item "Next"
if [ "$apply" = 0 ]; then echo "   Run again with --yes to do the items above."; fi
echo "   Quit Docker Desktop in Windows, then from $repo:"
echo "     pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -PlanOnly"
echo "     pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1"
