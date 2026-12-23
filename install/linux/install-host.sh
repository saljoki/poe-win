#!/bin/bash
# Installs the unprivileged Rooms host and its systemd unit. Run install.sh first: it installs the
# worker, the root launcher socket and the poe-rooms account that this host runs as.
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 077
die() { printf '%s\n' "$*" >&2; exit 1; }
usage='Usage as root: install-host.sh /absolute/path/to/published-host [trusted-sha256] | install-host.sh --rollback'
[[ $EUID == 0 && ( $# == 1 || $# == 2 ) ]] || die "$usage"
[[ $(uname -m) == x86_64 ]] && grep -Fxq 'ID=ubuntu' /etc/os-release && grep -Fxq 'VERSION_ID="24.04"' /etc/os-release || die 'Ubuntu 24.04 x64 required'
if grep -qi microsoft /proc/sys/kernel/osrelease || [[ -e /run/WSL || -e /proc/sys/fs/binfmt_misc/WSLInterop ]]; then die 'WSL is outside the verified boundary'; fi
[[ -d /run/systemd/system ]] || die 'systemd required'
dest=/usr/lib/poe-rooms-linux
unit=/usr/lib/systemd/system/poe-rooms-host.service
state=/var/lib/poe-rooms
back=$dest/.rollback
[[ -d $dest && ! -L $dest && $(stat -c '%u:%g:%a' "$dest") == '0:0:755' && -f $dest/.owned-v1 && -f $dest/worker ]] ||
    die 'Install the worker and launcher with install.sh first'
[[ ! -L $unit && ! -L $dest/host && ! -L $back && ! -L $state ]] || die 'Linked installation path'
account=$(getent passwd poe-rooms) || die 'Missing poe-rooms account; run install.sh first'
IFS=: read -r _ _ uid gid _ _ shell <<< "$account"
[[ $uid =~ ^[0-9]+$ && $uid != 0 && $shell == /usr/sbin/nologin && -f /usr/lib/sysusers.d/poe-rooms.conf ]] || die 'Unexpected poe-rooms account'

self_check() {
    # Run the payload as the host account with an empty environment. Anything but the banner fails.
    local out
    out=$(env -i PATH=/usr/bin:/bin HOME=/nonexistent DOTNET_EnableDiagnostics=0 \
        setpriv --reuid="$uid" --regid="$gid" --clear-groups --no-new-privs --inh-caps=-all --bounding-set=-all -- \
        "$1" --self-check 2>/dev/null) || return 1
    [[ $out == 'poe-rooms-host self-check v1' ]]
}

restart_if_running() { systemctl daemon-reload; systemctl try-restart poe-rooms-host.service; }

if [[ $1 == --rollback ]]; then
    [[ $# == 1 ]] || die "$usage"
    [[ -d $back && -f $back/host && -f $back/poe-rooms-host.service ]] || die 'No previous host release to roll back to'
    previous=$(mktemp "$dest/.host.XXXXXXXX")
    trap 'rm -f -- "$previous"' EXIT
    install -o root -g root -m 0755 -- "$back/host" "$previous"
    self_check "$previous" || die 'Previous host release failed its self-check; nothing changed'
    mv -fT -- "$previous" "$dest/host"
    install -o root -g root -m 0644 -- "$back/poe-rooms-host.service" "$unit"
    rm -rf -- "$back"
    restart_if_running
    printf 'Rolled back the Rooms host to the previous release.\n'
    exit 0
fi

digest=${2:-}
[[ -z $digest || $digest =~ ^[0-9a-f]{64}$ ]] || die 'Invalid SHA-256'
[[ $1 =~ ^(/[a-zA-Z0-9._+-]+)+$ && -f $1 && ! -L $1 && -x $1 ]] || die 'Invalid published host'
[[ $(realpath -e -- "$1") == "$1" ]] || die 'Published host path must be canonical'
if [[ -z $digest ]]; then
    entry=$1
    while :; do
        [[ $(stat -c '%u' -- "$entry") == 0 ]] || die 'Untrusted host owner; supply the expected SHA-256'
        mode=$(stat -c '%a' -- "$entry")
        (( (8#$mode & 8#022) == 0 )) || die 'Writable host path; supply the expected SHA-256'
        [[ $entry != / ]] || break
        entry=$(dirname -- "$entry")
    done
fi

stage=$(mktemp -d /run/.poe-rooms-host.XXXXXXXX)
tmp=''
trap 'rm -rf -- "$stage"; if [[ -n $tmp ]]; then rm -f -- "$tmp"; fi' EXIT
cat > "$stage/poe-rooms-host.service" <<'UNIT'
[Unit]
Description=Poe Rooms host (unprivileged, loopback only)
Wants=poe-rooms-launcher.socket
After=poe-rooms-launcher.socket
ConditionPathExists=/var/lib/poe-rooms/host.json

[Service]
Type=simple
User=poe-rooms
Group=poe-rooms
ExecStart=/usr/lib/poe-rooms-linux/host --serve /var/lib/poe-rooms
StateDirectory=poe-rooms
StateDirectoryMode=0700
UMask=0077
Environment=HOME=/var/lib/poe-rooms DOTNET_EnableDiagnostics=0
NoNewPrivileges=yes
CapabilityBoundingSet=
AmbientCapabilities=
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectKernelLogs=yes
ProtectControlGroups=yes
ProtectClock=yes
ProtectHostname=yes
ProtectProc=invisible
RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6
IPAddressDeny=any
IPAddressAllow=localhost
RestrictNamespaces=yes
RestrictRealtime=yes
RestrictSUIDSGID=yes
LockPersonality=yes
SystemCallArchitectures=native
SystemCallFilter=@system-service
Restart=on-failure
RestartSec=5s
# The host's own bounds: 45 s to stop, then up to 780 s for a turn that is still settling.
TimeoutStopSec=15min

[Install]
WantedBy=multi-user.target
UNIT
# This installer's own unit from before the longer stop limit. It is upgraded like any other release, with its rollback copy.
sed -e "/^# The host's own bounds: /d" -e 's/^TimeoutStopSec=15min$/TimeoutStopSec=60s/' "$stage/poe-rooms-host.service" > "$stage/previous.service"
# Refuse before changing anything: an unrelated or edited unit, or a state directory that is not private.
if [[ -e $unit ]]; then
    [[ -f $dest/.host-owned-v1 ]] || die 'Existing poe-rooms-host.service is not installer-owned'
    [[ -f $unit && $(stat -c '%u:%g:%a' "$unit") == '0:0:644' ]] &&
        { cmp -s -- "$stage/poe-rooms-host.service" "$unit" || cmp -s -- "$stage/previous.service" "$unit"; } ||
        die 'Existing poe-rooms-host.service differs; inspect it before reinstalling'
fi
if [[ -e $state ]]; then
    [[ -d $state && $(stat -c '%u:%g:%a' "$state") == "$uid:$gid:700" ]] || die 'Existing /var/lib/poe-rooms is not private to poe-rooms'
fi
tmp=$(mktemp "$dest/.host.XXXXXXXX")
install -o root -g root -m 0600 -- "$1" "$tmp"
if [[ -n $digest ]]; then
    actual=$(sha256sum -- "$tmp")
    [[ ${actual%% *} == "$digest" ]] || die 'Published host digest mismatch'
fi
chmod 0755 "$tmp"
self_check "$tmp" || die 'Published host failed its self-check; nothing changed'
if [[ -f $dest/host ]] && cmp -s -- "$tmp" "$dest/host" && [[ -e $unit ]] && cmp -s -- "$stage/poe-rooms-host.service" "$unit"; then
    printf 'Rooms host release already installed; nothing changed.\n'
    exit 0
fi
# Keep exactly one previous release for --rollback.
if [[ -f $dest/host && -e $unit ]]; then
    rm -rf -- "$back"
    install -d -o root -g root -m 0700 "$back"
    install -o root -g root -m 0755 -- "$dest/host" "$back/host"
    install -o root -g root -m 0644 -- "$unit" "$back/poe-rooms-host.service"
fi
[[ -f $dest/.host-owned-v1 ]] || install -m 0644 /dev/null "$dest/.host-owned-v1"
mv -fT -- "$tmp" "$dest/host"
tmp=''
install -o root -g root -m 0644 -- "$stage/poe-rooms-host.service" "$unit"
if ! systemd-analyze verify "$unit" >/dev/null 2>&1 || ! self_check "$dest/host"; then
    # Automatic rollback: the installed release must start; otherwise restore the previous one.
    if [[ -d $back ]]; then
        install -o root -g root -m 0755 -- "$back/host" "$dest/host"
        install -o root -g root -m 0644 -- "$back/poe-rooms-host.service" "$unit"
        rm -rf -- "$back"
        restart_if_running
        die 'Installed host failed verification; the previous release was restored'
    fi
    rm -f -- "$dest/host" "$unit"
    systemctl daemon-reload
    die 'Installed host failed verification and was removed'
fi
[[ -e $state ]] || install -d -o "$uid" -g "$gid" -m 0700 "$state"
systemctl daemon-reload
systemctl enable poe-rooms-host.service >/dev/null 2>&1
restart_if_running
printf 'Installed the Rooms host. It starts once %s/host.json exists; it listens on 127.0.0.1 only.\n' "$state"
