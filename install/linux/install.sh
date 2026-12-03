#!/bin/bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 077
die() { printf '%s\n' "$*" >&2; exit 1; }
[[ $EUID == 0 && $# == 1 ]] || die 'Usage as root: install.sh /absolute/path/to/published-worker'
[[ $1 =~ ^(/[a-zA-Z0-9._+-]+)+$ && -f $1 && ! -L $1 && -x $1 ]] || die 'Invalid published worker'
[[ $(uname -m) == x86_64 ]] && grep -Fxq 'ID=ubuntu' /etc/os-release && grep -Fxq 'VERSION_ID="24.04"' /etc/os-release || die 'Ubuntu 24.04 x64 required'
if grep -qi microsoft /proc/sys/kernel/osrelease || [[ -e /run/WSL || -e /proc/sys/fs/binfmt_misc/WSLInterop ]]; then die 'WSL is outside the verified fixture boundary'; fi
[[ -d /run/systemd/system && -f /sys/fs/cgroup/cgroup.controllers && -x /usr/bin/bwrap ]] || die 'systemd, unified cgroups and bubblewrap required'
src=$(dirname -- "$(realpath -- "${BASH_SOURCE[0]}")")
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
install -o root -g root -m 0755 -- "$1" "$tmp"
if [[ -r /sys/module/apparmor/parameters/enabled ]] && grep -q '^Y' /sys/module/apparmor/parameters/enabled; then
    command -v apparmor_parser >/dev/null || die 'AppArmor parser required'
    ptmp=$(mktemp /etc/apparmor.d/.poe-rooms-linux.XXXXXXXX)
    install -o root -g root -m 0644 -- "$src/poe-rooms-linux-fixture.apparmor" "$ptmp"
    apparmor_parser -r "$ptmp"
    mv -fT -- "$ptmp" "$profile"
fi
mv -fT -- "$tmp" "$dest/worker"
printf 'Installed offline Linux Rooms fixture. No persistent listener or provider login.\n'
