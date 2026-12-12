#!/bin/bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 077
die() { printf '%s\n' "$*" >&2; exit 1; }
[[ $EUID == 0 && ( $# == 1 || $# == 2 ) ]] || die 'Usage as root: install.sh /absolute/path/to/published-worker [trusted-sha256]'
digest=${2:-}
[[ -z $digest || $digest =~ ^[0-9a-f]{64}$ ]] || die 'Invalid SHA-256'
[[ $1 =~ ^(/[a-zA-Z0-9._+-]+)+$ && -f $1 && ! -L $1 && -x $1 ]] || die 'Invalid published worker'
[[ $(realpath -e -- "$1") == "$1" ]] || die 'Published worker path must be canonical'
[[ $(uname -m) == x86_64 ]] && grep -Fxq 'ID=ubuntu' /etc/os-release && grep -Fxq 'VERSION_ID="24.04"' /etc/os-release || die 'Ubuntu 24.04 x64 required'
if grep -qi microsoft /proc/sys/kernel/osrelease || [[ -e /run/WSL || -e /proc/sys/fs/binfmt_misc/WSLInterop ]]; then die 'WSL is outside the verified fixture boundary'; fi
[[ -d /run/systemd/system && -f /sys/fs/cgroup/cgroup.controllers && -x /usr/bin/bwrap ]] || die 'systemd, unified cgroups and bubblewrap required'
# For a mutable build directory the administrator must supply the expected digest independently.
# Without a pin, every ancestor and the file itself must be protected from non-root writers.
if [[ -z $digest ]]; then
    entry=$1
    while :; do
        [[ $(stat -c '%u' -- "$entry") == 0 ]] || die 'Untrusted worker owner; supply the expected SHA-256'
        mode=$(stat -c '%a' -- "$entry")
        (( (8#$mode & 8#022) == 0 )) || die 'Writable worker path; supply the expected SHA-256'
        [[ $entry != / ]] || break
        entry=$(dirname -- "$entry")
    done
fi
profile=/etc/apparmor.d/poe-rooms-linux-fixture
dest=/usr/lib/poe-rooms-linux
units=/usr/lib/systemd/system
sysusers=/usr/lib/sysusers.d/poe-rooms.conf
[[ ! -L $dest && ! -L $profile && ! -L $sysusers && ! -L $units/poe-rooms-launcher.socket && ! -L $units/poe-rooms-launcher.service ]] ||
    die 'Linked installation path'
if [[ -e $dest ]]; then
    [[ -d $dest && $(stat -c '%u:%g:%a' "$dest") == '0:0:755' && -f $dest/.owned-v1 && ! -L $dest/.owned-v1 ]] || die 'Unowned installation directory'
else
    [[ ! -e $profile ]] || die 'Existing AppArmor profile requires administrator review'
    [[ ! -e $sysusers && ! -e $units/poe-rooms-launcher.socket && ! -e $units/poe-rooms-launcher.service ]] ||
        die 'Existing Rooms launcher files require administrator review'
    ! getent passwd poe-rooms >/dev/null || die 'Existing poe-rooms account is not installer-owned'
fi
[[ ! -L $dest/worker ]] || die 'Linked worker path'
apparmor=false
if [[ -r /sys/module/apparmor/parameters/enabled ]] && grep -q '^Y' /sys/module/apparmor/parameters/enabled; then
    command -v apparmor_parser >/dev/null || die 'AppArmor parser required'
    apparmor=true
fi
# The launcher units, the host account and the worker are one release. Each managed file is either
# absent, byte-identical to this installer's copy, or the installer refuses before changing anything else.
stage=$(mktemp -d /run/.poe-rooms-install.XXXXXXXX)
trap 'rm -rf -- "$stage"' EXIT
printf 'u poe-rooms - "Poe Rooms host" /nonexistent /usr/sbin/nologin\n' > "$stage/poe-rooms.conf"
cat > "$stage/poe-rooms-launcher.socket" <<'UNIT'
[Unit]
Description=Poe Rooms turn launcher socket

[Socket]
ListenStream=/run/poe-rooms/launcher.sock
SocketUser=root
SocketGroup=poe-rooms
SocketMode=0660
DirectoryMode=0755
Accept=no
RemoveOnStop=yes

[Install]
WantedBy=sockets.target
UNIT
cat > "$stage/poe-rooms-launcher.service" <<'UNIT'
[Unit]
Description=Poe Rooms turn launcher (fixed offline sandbox only)
Requires=poe-rooms-launcher.socket
After=poe-rooms-launcher.socket

[Service]
Type=simple
ExecStart=/usr/lib/poe-rooms-linux/worker --launcher
User=root
Group=root
UMask=0077
Environment=HOME=/tmp DOTNET_EnableDiagnostics=0
NoNewPrivileges=yes
CapabilityBoundingSet=CAP_SYS_ADMIN
AmbientCapabilities=
SystemCallFilter=~@mount @module @reboot @swap @raw-io @clock @cpu-emulation @debug @obsolete
SystemCallErrorNumber=EPERM
SystemCallArchitectures=native
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
PrivateNetwork=yes
RestrictAddressFamilies=AF_UNIX
ProtectKernelModules=yes
ProtectKernelLogs=yes
ProtectClock=yes
ProtectHostname=yes
RestrictRealtime=yes
RestrictSUIDSGID=yes
LockPersonality=yes
KillMode=mixed
TimeoutStopSec=30s
UNIT
for pair in "poe-rooms.conf:$sysusers" "poe-rooms-launcher.socket:$units/poe-rooms-launcher.socket" \
    "poe-rooms-launcher.service:$units/poe-rooms-launcher.service"; do
    target=${pair#*:}
    if [[ -e $target ]]; then
        [[ -f $target && $(stat -c '%u:%g:%a' "$target") == '0:0:644' ]] && cmp -s -- "$stage/${pair%%:*}" "$target" ||
            die "Existing $(basename -- "$target") differs; inspect it before reinstalling"
    fi
done
if getent passwd poe-rooms >/dev/null; then
    [[ -f $sysusers ]] || die 'Existing poe-rooms account is not installer-owned'
fi
# Policy is part of this installer, never loaded from an adjacent checkout file.
cat > "$stage/policy" <<'POLICY'
abi <abi/4.0>,
include <tunables/global>
profile poe-rooms-linux-fixture flags=(unconfined) {
  userns,
}
POLICY
if [[ $apparmor == true && -e $profile ]]; then
    [[ -f $profile && $(stat -c '%u:%g:%a' "$profile") == '0:0:644' ]] && cmp -s -- "$stage/policy" "$profile" ||
        die 'Existing AppArmor policy differs; inspect it before reinstalling'
fi
# Verify the bytes that will be installed before changing anything. The staged copy lives in tmpfs, so bound it first;
# a payload that grows while it is copied is caught by the second check.
max_worker=$((512 * 1024 * 1024))
(( $(stat -c '%s' -- "$1") <= max_worker )) || die 'Published worker is larger than 512 MiB'
install -o root -g root -m 0600 -- "$1" "$stage/worker"
(( $(stat -c '%s' -- "$stage/worker") <= max_worker )) || die 'Published worker is larger than 512 MiB'
if [[ -n $digest ]]; then
    actual=$(sha256sum -- "$stage/worker")
    [[ ${actual%% *} == "$digest" ]] || die 'Published worker digest mismatch'
fi
# Every pre-change refusal is above this line. A later failure (policy load, account or socket) leaves at most the
# installer-owned directory and the files already renamed into place; a rerun of the same release accepts them.
# Each rename replaces one complete file. Unprivileged workers never write to either parent.
if [[ ! -e $dest ]]; then
    install -d -o root -g root -m 0755 "$dest"
    install -m 0644 /dev/null "$dest/.owned-v1"
fi
tmp=$(mktemp "$dest/.worker.XXXXXXXX")
ptmp=''
trap 'rm -f -- "$tmp"; if [[ -n $ptmp ]]; then rm -f -- "$ptmp"; fi; rm -rf -- "$stage"' EXIT
install -o root -g root -m 0600 -- "$stage/worker" "$tmp"
if [[ $apparmor == true ]]; then
    ptmp=$(mktemp /etc/apparmor.d/.poe-rooms-linux.XXXXXXXX)
    install -m 0644 -- "$stage/policy" "$ptmp"
    apparmor_parser -r "$ptmp" || die 'AppArmor policy did not load'
    mv -fT -- "$ptmp" "$profile"
fi
chmod 0755 "$tmp"
mv -fT -- "$tmp" "$dest/worker"
install -d -m 0755 /usr/lib/sysusers.d
install -o root -g root -m 0644 -- "$stage/poe-rooms.conf" "$sysusers"
systemd-sysusers "$sysusers"
account=$(getent passwd poe-rooms) || die 'Host account was not created'
IFS=: read -r _ _ uid _ _ _ shell <<< "$account"
[[ $uid =~ ^[0-9]+$ && $uid != 0 && $shell == /usr/sbin/nologin ]] || die 'Unexpected poe-rooms account'
install -o root -g root -m 0644 -- "$stage/poe-rooms-launcher.socket" "$units/poe-rooms-launcher.socket"
install -o root -g root -m 0644 -- "$stage/poe-rooms-launcher.service" "$units/poe-rooms-launcher.service"
systemctl daemon-reload
systemctl enable --now poe-rooms-launcher.socket >/dev/null 2>&1 || die 'Launcher socket did not start'
# A running launcher still holds the previous worker; restart it so new turns use this release.
systemctl try-restart poe-rooms-launcher.service
printf 'Installed offline Linux Rooms fixture and its root launcher socket. No provider login.\n'
