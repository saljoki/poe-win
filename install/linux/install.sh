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
[[ ! -L $dest && ! -L $profile ]] || die 'Linked installation path'
if [[ -e $dest ]]; then
    [[ -d $dest && $(stat -c '%u:%g:%a' "$dest") == '0:0:755' && -f $dest/.owned-v1 && ! -L $dest/.owned-v1 ]] || die 'Unowned installation directory'
else
    [[ ! -e $profile ]] || die 'Existing AppArmor profile requires administrator review'
    install -d -o root -g root -m 0755 "$dest"
    install -m 0644 /dev/null "$dest/.owned-v1"
fi
[[ ! -L $dest/worker ]] || die 'Linked worker path'
# Each rename replaces one complete file. Unprivileged workers never write to either parent.
tmp=$(mktemp "$dest/.worker.XXXXXXXX")
ptmp=''
trap 'rm -f -- "$tmp"; if [[ -n $ptmp ]]; then rm -f -- "$ptmp"; fi' EXIT
install -o root -g root -m 0600 -- "$1" "$tmp"
if [[ -n $digest ]]; then
    actual=$(sha256sum -- "$tmp")
    [[ ${actual%% *} == "$digest" ]] || die 'Published worker digest mismatch'
fi
if [[ -r /sys/module/apparmor/parameters/enabled ]] && grep -q '^Y' /sys/module/apparmor/parameters/enabled; then
    command -v apparmor_parser >/dev/null || die 'AppArmor parser required'
    ptmp=$(mktemp /etc/apparmor.d/.poe-rooms-linux.XXXXXXXX)
    # Policy is part of this installer, never loaded from an adjacent checkout file.
    cat > "$ptmp" <<'POLICY'
abi <abi/4.0>,
include <tunables/global>
profile poe-rooms-linux-fixture flags=(unconfined) {
  userns,
}
POLICY
    chmod 0644 "$ptmp"
    if [[ -e $profile ]]; then
        [[ -f $profile && $(stat -c '%u:%g:%a' "$profile") == '0:0:644' ]] && cmp -s -- "$ptmp" "$profile" ||
            die 'Existing AppArmor policy differs; inspect it before reinstalling'
    fi
    apparmor_parser -r "$ptmp"
    mv -fT -- "$ptmp" "$profile"
fi
chmod 0755 "$tmp"
mv -fT -- "$tmp" "$dest/worker"
printf 'Installed offline Linux Rooms fixture. No persistent listener or provider login.\n'
