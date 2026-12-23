#!/bin/bash
# Guard checks for install/linux/install.sh and install-host.sh, each scenario in its own private mount namespace.
#
# Every directory the installers write (/usr, /etc, /var, /run, /opt) is an overlay whose upper layer is discarded
# when the scenario ends, so the machine itself is never changed. systemctl, systemd-analyze, apparmor_parser and
# bwrap are logging stubs inside the namespace; systemd-sysusers, setpriv, getent, install and the rest are the real
# Ubuntu tools. The real-systemd behaviour stays covered by the two-boot guest drill.
#
# Usage, as root on a disposable Ubuntu 24.04 machine or container:
#   bash tests/Poe.Runtime.Linux.Tests/installer-checks.sh [installer-directory]
# The installer directory defaults to install/linux in this checkout (the mutation script points it at a copy).
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
export LC_ALL=C

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
worker_usage='Usage as root: install.sh /absolute/path/to/published-worker [trusted-sha256]'
host_usage='Usage as root: install-host.sh /absolute/path/to/published-host [trusted-sha256] | install-host.sh --rollback'
banner='poe-rooms-host self-check v1'
dest=/usr/lib/poe-rooms-linux
units=/usr/lib/systemd/system
sysusers=/usr/lib/sysusers.d/poe-rooms.conf
profile=/etc/apparmor.d/poe-rooms-linux-fixture
hunit=$units/poe-rooms-host.service
state_dir=/var/lib/poe-rooms
pay=/opt/poe-check
ctl=/run/poe-check

passed=0
pass() { passed=$((passed + 1)); printf 'PASS %s\n' "$1"; }
fail() { printf 'FAIL %s\n' "$1"; exit 1; }

# ---------------------------------------------------------------- namespace setup (runs inside unshare)

setup() {
    # Scratch lives in a tmpfs private to this namespace, so a killed scenario leaves nothing on the machine.
    mount -t tmpfs none /mnt
    W=/mnt
    for d in usr etc var run opt; do
        mkdir -p "$W/$d/u" "$W/$d/w"
        mount -t overlay overlay -o "lowerdir=/$d,upperdir=$W/$d/u,workdir=$W/$d/w" "/$d"
    done
    mount -t tmpfs none /sys/module
    mkdir -p /sys/module/apparmor/parameters
    printf 'N\n' > /sys/module/apparmor/parameters/enabled
    if [[ ! -f /sys/fs/cgroup/cgroup.controllers ]]; then mount -t tmpfs none /sys/fs/cgroup; : > /sys/fs/cgroup/cgroup.controllers; fi
    # A clean machine: nothing either installer manages, and no poe-rooms account.
    rm -rf -- "$dest" "$units"/poe-rooms-launcher.socket "$units"/poe-rooms-launcher.service "$hunit" "$sysusers" "$profile" "$state_dir" /run/WSL
    for f in passwd group shadow gshadow; do [[ ! -f /etc/$f ]] || sed -i '/^poe-rooms:/d' "/etc/$f"; done
    rm -f /etc/os-release
    printf 'NAME="Ubuntu"\nVERSION_ID="24.04"\nID=ubuntu\n' > /etc/os-release
    # systemd-sysusers asks userdb over /run/systemd/userdb when it exists; the sockets under the /run overlay do not
    # answer, so the namespace falls back to the files it can see.
    rm -rf /run/systemd/userdb
    mkdir -p /run/systemd/system "$ctl"
    stub /usr/bin/systemctl 'printf "systemctl %s\n" "$*" >> /run/poe-check/calls; [[ ! -e /run/poe-check/systemctl-fails || $1 != enable ]]'
    stub /usr/bin/systemd-analyze 'printf "systemd-analyze %s\n" "$*" >> /run/poe-check/calls; [[ ! -e /run/poe-check/verify-fails ]]'
    stub /usr/sbin/apparmor_parser 'printf "apparmor_parser %s\n" "$*" >> /run/poe-check/calls; [[ ! -e /run/poe-check/parser-fails ]]'
    stub /usr/bin/bwrap 'exit 0'
    : > "$ctl/calls"
    install -d -o root -g root -m 0755 "$pay" /opt/poe-check-installers
    # Readable by every account, so the non-root refusals are the installers' own (a checkout may be private).
    install -m 0644 "$installers/install.sh" "$installers/install-host.sh" /opt/poe-check-installers
    installers=/opt/poe-check-installers
    # Nothing a scenario writes to /tmp (markers, link targets) reaches the real /tmp.
    mount -t tmpfs none /tmp
    printf '#!/bin/sh\necho worker A\n' > "$pay/worker-a"
    printf '#!/bin/sh\necho worker B\n' > "$pay/worker-b"
    # The self-check payload proves how the installer runs it: as poe-rooms only, no supplementary groups,
    # no_new_privs, no capabilities and an empty environment apart from the three fixed variables.
    for release in a b; do
        cat > "$pay/host-$release" <<PAYLOAD
#!/bin/sh
# host release $release
[ "\$#" = 1 ] && [ "\$1" = --self-check ] || exit 9
[ "\$(id -u)" != 0 ] && [ "\$(id -un)" = poe-rooms ] && [ "\$(id -gn)" = poe-rooms ] && [ "\$(id -G)" = "\$(id -g)" ] || exit 9
[ "\$(id -ru)" = "\$(id -u)" ] && [ "\$(id -rg)" = "\$(id -g)" ] || exit 9
[ "\$PATH" = /usr/bin:/bin ] && [ "\$HOME" = /nonexistent ] && [ "\$DOTNET_EnableDiagnostics" = 0 ] && [ -z "\${POE_CHECK_LEAK:-}" ] || exit 9
[ "\$(env | wc -l)" -le 4 ] || exit 9
for field in NoNewPrivs:1 CapInh:0000000000000000 CapPrm:0000000000000000 CapEff:0000000000000000 CapBnd:0000000000000000 CapAmb:0000000000000000; do
    grep -q "^\${field%%:*}:[[:space:]]*\${field#*:}\\\$" /proc/self/status || exit 9
done
echo '$banner'
PAYLOAD
    done
    printf '#!/bin/sh\necho "poe-rooms-host self-check v0"\n' > "$pay/host-wrong-banner"
    printf '#!/bin/sh\necho "%s"\nexit 1\n' "$banner" > "$pay/host-banner-fails"
    # Passes its first self-check only: the installer must check the installed copy again.
    printf '#!/bin/sh\n[ ! -e /tmp/.poe-check-once ] || exit 1\n: > /tmp/.poe-check-once\necho "%s"\n' "$banner" > "$pay/host-once"
    cp /bin/false "$pay/host-broken"
    chmod 0755 "$pay"/*
    export POE_CHECK_LEAK=1
}

stub() { printf '#!/bin/bash\n%s\n' "$2" > "$1"; chmod 0755 "$1"; }
sum() { local s; s=$(sha256sum -- "$1"); printf '%s' "${s%% *}"; }

# Everything either installer manages, with owners, modes, link targets and contents.
snapshot() {
    local p
    for p in "$dest" "$units/poe-rooms-launcher.socket" "$units/poe-rooms-launcher.service" "$hunit" "$sysusers" "$profile" "$state_dir"; do
        if [[ -e $p || -L $p ]]; then
            find "$p" -printf '%p %y %U:%G %m %l\n' | sort
            find "$p" -type f -exec sha256sum {} + | sort
        else
            printf 'absent %s\n' "$p"
        fi
    done
    getent passwd poe-rooms || echo 'no poe-rooms account'
    sha256sum /etc/passwd /etc/group /etc/shadow /etc/gshadow 2>/dev/null
    leftovers
}

# Staging and temporary files either installer may create; none may survive any run.
leftovers() {
    find "$dest" /etc/apparmor.d /run -maxdepth 1 \( -name '.worker.*' -o -name '.host.*' -o -name '.poe-rooms-linux.*' \
        -o -name '.poe-rooms-install.*' -o -name '.poe-rooms-host.*' \) -print 2>/dev/null | sort || true
}

# Bounded, so a mutant that blocks (for example writing into a pipe) fails instead of hanging.
worker() { timeout --kill-after=5 120 bash "$installers/install.sh" "$@"; }
# A non-empty inheritable set proves the self-check clears it.
host() { timeout --kill-after=5 120 setpriv --inh-caps=+net_raw -- bash "$installers/install-host.sh" "$@"; }
as_nobody() { setpriv --reuid=65534 --regid=65534 --clear-groups -- "$@"; }

# refuses MESSAGE DESCRIPTION COMMAND...: nonzero exit, exactly MESSAGE as the last error line, nothing changed.
refuses() {
    local message=$1 description=$2 before after
    shift 2
    before=$(snapshot)
    if "$@" > "$W/out" 2> "$W/err"; then fail "$description (accepted)"; fi
    [[ $(tail -n 1 "$W/err") == "$message" ]] || fail "$description: expected '$message', got '$(tail -n 1 "$W/err")'"
    after=$(snapshot)
    [[ $before == "$after" ]] || fail "$description: changed installed state"
    pass "$description"
}

# refuses_late MESSAGE DESCRIPTION COMMAND...: a post-change verification refusal (state may differ).
refuses_late() {
    local message=$1 description=$2
    shift 2
    if "$@" > "$W/out" 2> "$W/err"; then fail "$description (accepted)"; fi
    [[ $(tail -n 1 "$W/err") == "$message" ]] || fail "$description: expected '$message', got '$(tail -n 1 "$W/err")'"
    [[ -z $(leftovers) ]] || fail "$description: left staging files: $(leftovers | tr '\n' ' ')"
    pass "$description"
}

succeeds() {
    local message=$1 description=$2
    shift 2
    "$@" > "$W/out" 2> "$W/err" || fail "$description: $(tail -n 3 "$W/err" | tr '\n' ' ')"
    [[ $(tail -n 1 "$W/out") == "$message" ]] || fail "$description: unexpected output '$(tail -n 1 "$W/out")'"
    pass "$description"
}

# fifo_refuses PATH CONTENT MESSAGE DESCRIPTION: a root-owned 0644 pipe in place of a managed file, whose reader gets
# byte-identical content, must still be refused (only a regular file is the installer's own).
fifo_refuses() {
    local run=${5:-worker}
    rm -f -- "$1"
    mkfifo -m 0644 "$1"
    cat "$2" > "$1" &
    local writer=$!
    if [[ $run == worker ]]; then refuses "$3" "$4" worker "$pay/worker-b"; else refuses "$3" "$4" host "$pay/host-b"; fi
    kill "$writer" 2>/dev/null || true
    wait "$writer" 2>/dev/null || true
    rm -f -- "$1"
}

worker_ok='Installed offline Linux Rooms fixture and its root launcher socket. No provider login.'
host_ok="Installed the Rooms host. It starts once $state_dir/host.json exists; it listens on 127.0.0.1 only."
host_same='Rooms host release already installed; nothing changed.'
rolled='Rolled back the Rooms host to the previous release.'

install_worker() { succeeds "$worker_ok" "${1:-worker installs}" worker "$pay/worker-a" "$(sum "$pay/worker-a")"; }
install_host() { succeeds "$host_ok" "${1:-host installs}" host "$pay/host-a"; }

# ---------------------------------------------------------------- install.sh

s_worker_arguments() {
    refuses "$worker_usage" 'install.sh refuses a non-root caller' as_nobody bash "$installers/install.sh" "$pay/worker-a"
    refuses "$worker_usage" 'install.sh refuses no arguments' worker
    refuses "$worker_usage" 'install.sh refuses three arguments' worker "$pay/worker-a" "$(sum "$pay/worker-a")" extra
    refuses 'Invalid SHA-256' 'install.sh refuses an upper-case digest' worker "$pay/worker-a" "$(sum "$pay/worker-a" | tr a-f A-F)"
    refuses 'Invalid SHA-256' 'install.sh refuses a short digest' worker "$pay/worker-a" abc
    refuses 'Invalid published worker' 'install.sh refuses a relative worker path' bash -c "cd / && exec bash '$installers/install.sh' opt/poe-check/worker-a"
    cp "$pay/worker-a" "$pay/worker a"
    refuses 'Invalid published worker' 'install.sh refuses a worker path outside the safe character set' worker "$pay/worker a"
    ln -s "$pay/worker-a" "$pay/worker-link"
    refuses 'Invalid published worker' 'install.sh refuses a linked worker' worker "$pay/worker-link"
    install -m 0644 "$pay/worker-a" "$pay/worker-noexec"
    refuses 'Invalid published worker' 'install.sh refuses a worker that is not executable' worker "$pay/worker-noexec"
    refuses 'Invalid published worker' 'install.sh refuses a directory as the worker' worker "$pay"
    refuses 'Published worker path must be canonical' 'install.sh refuses a non-canonical worker path' worker "$pay/../poe-check/worker-a"
    ln -s "$pay" /opt/poe-check-link
    refuses 'Published worker path must be canonical' 'install.sh refuses a worker reached through a linked directory' worker /opt/poe-check-link/worker-a
}

s_worker_platform() {
    printf 'NAME="Ubuntu"\nVERSION_ID="22.04"\nID=ubuntu\n' > /etc/os-release
    refuses 'Ubuntu 24.04 x64 required' 'install.sh refuses Ubuntu 22.04' worker "$pay/worker-a"
    printf 'NAME="Debian"\nVERSION_ID="24.04"\nID=debian\n' > /etc/os-release
    refuses 'Ubuntu 24.04 x64 required' 'install.sh refuses another distribution' worker "$pay/worker-a"
    printf 'NAME="Ubuntu"\nVERSION_ID="24.04"\nID=ubuntu\n' > /etc/os-release
    mv /usr/bin/uname /usr/bin/uname.real
    stub /usr/bin/uname 'echo aarch64'
    refuses 'Ubuntu 24.04 x64 required' 'install.sh refuses another architecture' worker "$pay/worker-a"
    mv -f /usr/bin/uname.real /usr/bin/uname
    mkdir /run/WSL
    refuses 'WSL is outside the verified fixture boundary' 'install.sh refuses WSL (/run/WSL)' worker "$pay/worker-a"
    rmdir /run/WSL
    printf '6.6.0-microsoft-standard-WSL2\n' > "$W/osrelease"
    mount --bind "$W/osrelease" /proc/sys/kernel/osrelease
    refuses 'WSL is outside the verified fixture boundary' 'install.sh refuses a WSL kernel' worker "$pay/worker-a"
    umount /proc/sys/kernel/osrelease
    rm -rf /run/systemd/system
    refuses 'systemd, unified cgroups and bubblewrap required' 'install.sh refuses a machine without systemd' worker "$pay/worker-a"
    mkdir /run/systemd/system
    rm /usr/bin/bwrap
    refuses 'systemd, unified cgroups and bubblewrap required' 'install.sh refuses a machine without bubblewrap' worker "$pay/worker-a"
    stub /usr/bin/bwrap 'exit 0'
    mount -t tmpfs none /sys/fs/cgroup
    refuses 'systemd, unified cgroups and bubblewrap required' 'install.sh refuses a machine without unified cgroups' worker "$pay/worker-a"
}

s_worker_trust() {
    chown 65534:65534 "$pay/worker-a"
    refuses 'Untrusted worker owner; supply the expected SHA-256' 'install.sh refuses a worker owned by another account without a digest' worker "$pay/worker-a"
    chown 0:0 "$pay/worker-a"
    chown 65534 "$pay"
    refuses 'Untrusted worker owner; supply the expected SHA-256' 'install.sh refuses a worker in a directory owned by another account' worker "$pay/worker-a"
    chown 0 "$pay"
    chmod 0775 "$pay/worker-a"
    refuses 'Writable worker path; supply the expected SHA-256' 'install.sh refuses a group-writable worker without a digest' worker "$pay/worker-a"
    chmod 0755 "$pay/worker-a"
    chmod 0757 "$pay"
    refuses 'Writable worker path; supply the expected SHA-256' 'install.sh refuses a worker under a world-writable directory' worker "$pay/worker-a"
    chmod 0755 /opt
    chmod 0757 /opt
    refuses 'Writable worker path; supply the expected SHA-256' 'install.sh checks every ancestor of the worker' worker "$pay/worker-a"
    chmod 0755 /opt "$pay"
    chmod 0775 "$pay/worker-a"
    succeeds "$worker_ok" 'install.sh accepts a writable worker with its independent digest' worker "$pay/worker-a" "$(sum "$pay/worker-a")"
}

s_worker_install() {
    succeeds "$worker_ok" 'install.sh installs from a root-only path without a digest' worker "$pay/worker-a"
    cmp -s "$pay/worker-a" "$dest/worker" && [[ $(stat -c '%u:%g:%a' "$dest/worker") == 0:0:755 && $(stat -c '%u:%g:%a' "$dest") == 0:0:755 && -f $dest/.owned-v1 ]] ||
        fail 'install.sh installs the worker root-owned 0755 in an installer-owned directory'
    pass 'install.sh installs the worker root-owned 0755 in an installer-owned directory'
    for f in "$sysusers" "$units/poe-rooms-launcher.socket" "$units/poe-rooms-launcher.service"; do
        [[ $(stat -c '%u:%g:%a' "$f") == 0:0:644 ]] || fail "install.sh installs $f root-owned 0644"
    done
    grep -Fxq 'SocketMode=0660' "$units/poe-rooms-launcher.socket" && grep -Fxq 'SocketGroup=poe-rooms' "$units/poe-rooms-launcher.socket" &&
        grep -Fxq 'CapabilityBoundingSet=CAP_SYS_ADMIN' "$units/poe-rooms-launcher.service" && grep -Fxq 'NoNewPrivileges=yes' "$units/poe-rooms-launcher.service" ||
        fail 'install.sh installs the launcher socket and hardened service'
    pass 'install.sh installs root-owned 0644 launcher units with the socket group, capability bound and no_new_privs'
    IFS=: read -r _ _ uid _ _ _ shell <<< "$(getent passwd poe-rooms)"
    [[ $uid != 0 && $shell == /usr/sbin/nologin ]] || fail 'install.sh creates an unprivileged no-login poe-rooms account'
    pass 'install.sh creates an unprivileged no-login poe-rooms account through sysusers'
    grep -Fxq 'systemctl daemon-reload' "$ctl/calls" && grep -Fxq 'systemctl enable --now poe-rooms-launcher.socket' "$ctl/calls" &&
        grep -Fxq 'systemctl try-restart poe-rooms-launcher.service' "$ctl/calls" || fail 'install.sh reloads, enables the socket and restarts a running launcher'
    pass 'install.sh reloads, enables the socket and restarts a running launcher'
    ! grep -q '^apparmor_parser' "$ctl/calls" || fail 'install.sh loads no AppArmor policy when AppArmor is disabled'
    pass 'install.sh loads no AppArmor policy when AppArmor is disabled'
    local before
    before=$(snapshot)
    succeeds "$worker_ok" 'install.sh reruns the installed release' worker "$pay/worker-a"
    [[ $(snapshot) == "$before" ]] || fail 'install.sh rerun changes nothing'
    pass 'install.sh rerun changes nothing'
    refuses 'Published worker digest mismatch' 'install.sh refuses a wrong digest and keeps the installed worker' worker "$pay/worker-b" "$(sum "$pay/worker-a")"
    succeeds "$worker_ok" 'install.sh upgrades the worker' worker "$pay/worker-b"
    cmp -s "$pay/worker-b" "$dest/worker" || fail 'install.sh upgrade replaces the worker'
    pass 'install.sh upgrade replaces the worker'
    [[ -z $(find "$dest" -name '.worker.*') && -z $(find /run -maxdepth 1 -name '.poe-rooms-install.*') ]] || fail 'install.sh leaves no staging files'
    pass 'install.sh leaves no staging files'
}

s_worker_fresh_refusals() {
    ln -s /tmp "$dest"
    refuses 'Linked installation path' 'install.sh refuses a linked installation directory' worker "$pay/worker-a"
    rm "$dest"
    mkdir -p /etc/apparmor.d
    ln -s /dev/null "$profile"
    refuses 'Linked installation path' 'install.sh refuses a linked AppArmor profile path' worker "$pay/worker-a"
    rm "$profile"
    mkdir -p "$(dirname "$sysusers")"
    ln -s /dev/null "$sysusers"
    refuses 'Linked installation path' 'install.sh refuses a linked sysusers path' worker "$pay/worker-a"
    rm "$sysusers"
    ln -s /dev/null "$units/poe-rooms-launcher.socket"
    refuses 'Linked installation path' 'install.sh refuses a linked launcher socket unit' worker "$pay/worker-a"
    rm "$units/poe-rooms-launcher.socket"
    ln -s /dev/null "$units/poe-rooms-launcher.service"
    refuses 'Linked installation path' 'install.sh refuses a linked launcher service unit' worker "$pay/worker-a"
    rm "$units/poe-rooms-launcher.service"
    printf 'profile x {}\n' > "$profile"
    refuses 'Existing AppArmor profile requires administrator review' 'install.sh refuses a fresh install over an existing profile' worker "$pay/worker-a"
    rm "$profile"
    printf 'u poe-rooms - - /\n' > "$sysusers"
    refuses 'Existing Rooms launcher files require administrator review' 'install.sh refuses a fresh install over an existing sysusers file' worker "$pay/worker-a"
    rm "$sysusers"
    printf '[Socket]\n' > "$units/poe-rooms-launcher.socket"
    refuses 'Existing Rooms launcher files require administrator review' 'install.sh refuses a fresh install over an existing socket unit' worker "$pay/worker-a"
    rm "$units/poe-rooms-launcher.socket"
    printf '[Service]\n' > "$units/poe-rooms-launcher.service"
    refuses 'Existing Rooms launcher files require administrator review' 'install.sh refuses a fresh install over an existing service unit' worker "$pay/worker-a"
    rm "$units/poe-rooms-launcher.service"
    useradd --system --no-create-home --shell /usr/sbin/nologin poe-rooms
    refuses 'Existing poe-rooms account is not installer-owned' 'install.sh refuses a fresh install over an existing poe-rooms account' worker "$pay/worker-a"
    userdel poe-rooms
    mkdir "$dest"
    refuses 'Unowned installation directory' 'install.sh refuses an installation directory without its ownership marker' worker "$pay/worker-a"
    : > "$dest/.owned-v1"
    chmod 0775 "$dest"
    refuses 'Unowned installation directory' 'install.sh refuses a group-writable installation directory' worker "$pay/worker-a"
    chmod 0755 "$dest"
    chown 65534 "$dest"
    refuses 'Unowned installation directory' 'install.sh refuses an installation directory owned by another account' worker "$pay/worker-a"
    chown 0 "$dest"
    rm "$dest/.owned-v1"
    ln -s /dev/null "$dest/.owned-v1"
    refuses 'Unowned installation directory' 'install.sh refuses a linked ownership marker' worker "$pay/worker-a"
    rm "$dest/.owned-v1"
    ln -s "$pay/worker-a" "$dest/.owned-v1"
    refuses 'Unowned installation directory' 'install.sh refuses an ownership marker linked to a regular file' worker "$pay/worker-a"
    rm -r "$dest"
    : > "$dest"
    refuses 'Unowned installation directory' 'install.sh refuses a file in place of the installation directory' worker "$pay/worker-a"
    rm "$dest"
    refuses 'Published worker digest mismatch' 'install.sh refuses a wrong digest on a fresh install before creating anything' worker "$pay/worker-a" "$(sum "$pay/worker-b")"
    printf 'Y\n' > /sys/module/apparmor/parameters/enabled
    mv /usr/sbin/apparmor_parser "$W/parser"
    refuses 'AppArmor parser required' 'install.sh refuses enabled AppArmor without its parser before creating anything' worker "$pay/worker-a"
    mv "$W/parser" /usr/sbin/apparmor_parser
    printf 'N\n' > /sys/module/apparmor/parameters/enabled
    install_worker 'install.sh installs after the refused fresh attempts'
}

s_worker_upgrade_refusals() {
    install_worker
    mv "$dest/worker" "$W/worker"
    ln -s "$W/worker" "$dest/worker"
    refuses 'Linked worker path' 'install.sh refuses a linked installed worker' worker "$pay/worker-a"
    rm "$dest/worker"
    mv "$W/worker" "$dest/worker"
    local f name
    for f in "$sysusers" "$units/poe-rooms-launcher.socket" "$units/poe-rooms-launcher.service"; do
        name=$(basename "$f")
        cp -p "$f" "$W/keep"
        printf '# administrator edit\n' >> "$f"
        refuses "Existing $name differs; inspect it before reinstalling" "install.sh refuses an edited $name" worker "$pay/worker-b"
        cp -p "$W/keep" "$f"
        chmod 0664 "$f"
        refuses "Existing $name differs; inspect it before reinstalling" "install.sh refuses a group-writable $name" worker "$pay/worker-b"
        chmod 0644 "$f"
        chown 65534 "$f"
        refuses "Existing $name differs; inspect it before reinstalling" "install.sh refuses $name owned by another account" worker "$pay/worker-b"
        chown 0 "$f"
        rm "$f"
        mkdir "$f"
        refuses "Existing $name differs; inspect it before reinstalling" "install.sh refuses a directory in place of $name" worker "$pay/worker-b"
        rmdir "$f"
        fifo_refuses "$f" "$W/keep" "Existing $name differs; inspect it before reinstalling" "install.sh refuses a pipe that serves the identical $name"
        cp -p "$W/keep" "$f"
    done
    rm "$sysusers"
    refuses 'Existing poe-rooms account is not installer-owned' 'install.sh refuses an account whose sysusers file was removed' worker "$pay/worker-b"
}

s_worker_account() {
    install_worker
    sed -i '/^poe-rooms:/d' /etc/passwd
    printf 'poe-rooms:x:0:0:Poe Rooms host:/nonexistent:/usr/sbin/nologin\n' >> /etc/passwd
    refuses_late 'Unexpected poe-rooms account' 'install.sh refuses a poe-rooms account with UID 0' worker "$pay/worker-a"
    sed -i '/^poe-rooms:/d' /etc/passwd
    printf 'poe-rooms:x:987:987:Poe Rooms host:/nonexistent:/bin/bash\n' >> /etc/passwd
    refuses_late 'Unexpected poe-rooms account' 'install.sh refuses a poe-rooms account with a login shell' worker "$pay/worker-a"
    sed -i '/^poe-rooms:/d' /etc/passwd
    stub /usr/bin/systemd-sysusers 'exit 0'
    refuses_late 'Host account was not created' 'install.sh refuses when sysusers creates no account' worker "$pay/worker-a"
}

s_worker_launcher_start() {
    : > "$ctl/systemctl-fails"
    refuses_late 'Launcher socket did not start' 'install.sh reports a launcher socket that does not start' worker "$pay/worker-a"
}

s_worker_staged_copy() {
    local a
    a=$(sum "$pay/worker-a")
    cp "$pay/worker-a" "$W/worker-a"
    mv /usr/bin/install /usr/bin/install.real
    # The staged copy differs from the payload the digest names: the digest is checked on the staged bytes.
    stub /usr/bin/install 'last=${!#}; /usr/bin/install.real "$@" || exit; if [[ $last == /run/.poe-rooms-install.*/worker ]]; then cat /opt/poe-check/worker-b > "$last"; fi'
    refuses 'Published worker digest mismatch' 'install.sh checks the digest of the staged copy, not of the payload path' worker "$pay/worker-a" "$a"
    # The payload changes after it was staged and verified: the installed worker is the verified staged copy.
    stub /usr/bin/install 'last=${!#}; /usr/bin/install.real "$@" || exit; if [[ $last == /run/.poe-rooms-install.*/worker ]]; then stat -c %u:%g:%a "${last%/*}" "$last" > /run/poe-check/stage; cat /opt/poe-check/worker-b > /opt/poe-check/worker-a; fi'
    succeeds "$worker_ok" 'install.sh installs when the payload changes after staging' worker "$pay/worker-a" "$a"
    cmp -s "$W/worker-a" "$dest/worker" || fail 'install.sh installs the verified staged copy, not the payload path read again'
    pass 'install.sh installs the verified staged copy, not the payload path read again'
    [[ $(tr '\n' ' ' < "$ctl/stage") == '0:0:700 0:0:600 ' ]] || fail 'install.sh stages in a root-only directory'
    pass 'install.sh stages in a root-only directory'
    truncate -s $((512 * 1024 * 1024 + 1)) "$pay/worker-big"
    chmod 0755 "$pay/worker-big"
    : > "$ctl/staged"
    stub /usr/bin/install 'last=${!#}; [[ $last != /run/.poe-rooms-install.*/worker ]] || echo "$last" >> /run/poe-check/staged; exec /usr/bin/install.real "$@"'
    refuses 'Published worker is larger than 512 MiB' 'install.sh refuses an oversized worker' worker "$pay/worker-big"
    [[ ! -s $ctl/staged ]] || fail 'install.sh refuses an oversized worker before copying it into tmpfs'
    pass 'install.sh refuses an oversized worker before copying it into tmpfs'
    mv -f /usr/bin/install.real /usr/bin/install
}

s_worker_policy_failure() {
    printf 'Y\n' > /sys/module/apparmor/parameters/enabled
    mkdir -p /etc/apparmor.d
    : > "$ctl/parser-fails"
    refuses_late 'AppArmor policy did not load' 'install.sh reports a policy the kernel refuses' worker "$pay/worker-a"
    [[ ! -e $dest/worker && ! -e $profile && ! -e $sysusers && -z $(getent passwd poe-rooms) && $(find "$dest" -mindepth 1 | wc -l) == 1 ]] ||
        fail 'install.sh policy failure leaves only its empty installer-owned directory'
    pass 'install.sh policy failure leaves only its empty installer-owned directory'
    rm "$ctl/parser-fails"
    install_worker 'install.sh installs on the rerun after a policy failure'
}

s_worker_apparmor() {
    install_worker 'install.sh installs a release first with AppArmor disabled'
    printf 'Y\n' > /sys/module/apparmor/parameters/enabled
    mv /usr/sbin/apparmor_parser "$W/parser"
    refuses 'AppArmor parser required' 'install.sh refuses an upgrade with enabled AppArmor and no parser' worker "$pay/worker-b"
    mv "$W/parser" /usr/sbin/apparmor_parser
    mkdir -p /etc/apparmor.d
    install_worker 'install.sh upgrades with AppArmor enabled'
    grep -q '^apparmor_parser -r /etc/apparmor.d/\.poe-rooms-linux\.' "$ctl/calls" && [[ $(stat -c '%u:%g:%a' "$profile") == 0:0:644 ]] &&
        grep -Fxq 'profile poe-rooms-linux-fixture flags=(unconfined) {' "$profile" && grep -Fxq '  userns,' "$profile" ||
        fail 'install.sh loads and installs its embedded AppArmor profile'
    pass 'install.sh loads and installs its embedded AppArmor profile root-owned 0644'
    cp -p "$profile" "$W/profile"
    printf '# administrator edit\n' >> "$profile"
    refuses 'Existing AppArmor policy differs; inspect it before reinstalling' 'install.sh refuses an edited AppArmor profile' worker "$pay/worker-b"
    cp -p "$W/profile" "$profile"
    chmod 0664 "$profile"
    refuses 'Existing AppArmor policy differs; inspect it before reinstalling' 'install.sh refuses a group-writable AppArmor profile' worker "$pay/worker-b"
    chmod 0644 "$profile"
    chown 65534 "$profile"
    refuses 'Existing AppArmor policy differs; inspect it before reinstalling' 'install.sh refuses an AppArmor profile owned by another account' worker "$pay/worker-b"
    chown 0 "$profile"
    cp -p "$profile" "$W/profile"
    fifo_refuses "$profile" "$W/profile" 'Existing AppArmor policy differs; inspect it before reinstalling' 'install.sh refuses a pipe that serves the identical AppArmor profile'
    cp -p "$W/profile" "$profile"
    local calls
    calls=$(grep -c '^apparmor_parser' "$ctl/calls")
    printf '# administrator edit\n' >> "$profile"
    refuses 'Existing AppArmor policy differs; inspect it before reinstalling' 'install.sh refuses an edited profile again' worker "$pay/worker-b"
    [[ $(grep -c '^apparmor_parser' "$ctl/calls") == "$calls" ]] || fail 'install.sh never loads policy when it refuses the profile'
    pass 'install.sh never loads policy when it refuses the profile'
}

# ---------------------------------------------------------------- install-host.sh

s_host_arguments() {
    install_worker
    refuses "$host_usage" 'install-host.sh refuses a non-root caller' as_nobody bash "$installers/install-host.sh" "$pay/host-a"
    refuses "$host_usage" 'install-host.sh refuses no arguments' host
    refuses "$host_usage" 'install-host.sh refuses three arguments' host "$pay/host-a" "$(sum "$pay/host-a")" extra
    refuses "$host_usage" 'install-host.sh refuses --rollback with another argument' host --rollback extra
    refuses 'Invalid SHA-256' 'install-host.sh refuses an upper-case digest' host "$pay/host-a" "$(sum "$pay/host-a" | tr a-f A-F)"
    refuses 'Invalid published host' 'install-host.sh refuses a relative host path' bash -c "cd / && exec setpriv --inh-caps=+net_raw -- bash '$installers/install-host.sh' opt/poe-check/host-a"
    cp -p "$pay/host-a" "$pay/host a"
    refuses 'Invalid published host' 'install-host.sh refuses a host path outside the safe character set' host "$pay/host a"
    ln -s "$pay/host-a" "$pay/host-link"
    refuses 'Invalid published host' 'install-host.sh refuses a linked host' host "$pay/host-link"
    install -m 0644 "$pay/host-a" "$pay/host-noexec"
    refuses 'Invalid published host' 'install-host.sh refuses a host that is not executable' host "$pay/host-noexec"
    refuses 'Published host path must be canonical' 'install-host.sh refuses a non-canonical host path' host "$pay/../poe-check/host-a"
    chown 65534 "$pay/host-a"
    refuses 'Untrusted host owner; supply the expected SHA-256' 'install-host.sh refuses a host owned by another account without a digest' host "$pay/host-a"
    chown 0 "$pay/host-a"
    chmod 0757 "$pay"
    refuses 'Writable host path; supply the expected SHA-256' 'install-host.sh refuses a host under a world-writable directory' host "$pay/host-a"
    chmod 0755 "$pay"
    chmod 0775 "$pay/host-a"
    refuses 'Writable host path; supply the expected SHA-256' 'install-host.sh refuses a group-writable host without a digest' host "$pay/host-a"
    succeeds "$host_ok" 'install-host.sh accepts a writable host with its independent digest' host "$pay/host-a" "$(sum "$pay/host-a")"
}

s_host_platform() {
    install_worker
    printf 'NAME="Ubuntu"\nVERSION_ID="22.04"\nID=ubuntu\n' > /etc/os-release
    refuses 'Ubuntu 24.04 x64 required' 'install-host.sh refuses Ubuntu 22.04' host "$pay/host-a"
    printf 'NAME="Ubuntu"\nVERSION_ID="24.04"\nID=ubuntu\n' > /etc/os-release
    mkdir /run/WSL
    refuses 'WSL is outside the verified boundary' 'install-host.sh refuses WSL' host "$pay/host-a"
    rmdir /run/WSL
    rm -rf /run/systemd/system
    refuses 'systemd required' 'install-host.sh refuses a machine without systemd' host "$pay/host-a"
}

s_host_prerequisites() {
    refuses 'Install the worker and launcher with install.sh first' 'install-host.sh requires the worker installation' host "$pay/host-a"
    install_worker
    rm "$dest/worker"
    refuses 'Install the worker and launcher with install.sh first' 'install-host.sh requires the installed worker' host "$pay/host-a"
    install_worker
    chmod 0775 "$dest"
    refuses 'Install the worker and launcher with install.sh first' 'install-host.sh refuses a group-writable installation directory' host "$pay/host-a"
    chmod 0755 "$dest"
    mv "$dest/.owned-v1" "$W/owned"
    refuses 'Install the worker and launcher with install.sh first' 'install-host.sh refuses an installation directory without its marker' host "$pay/host-a"
    mv "$W/owned" "$dest/.owned-v1"
    for link in "$hunit" "$dest/host" "$dest/.rollback" "$state_dir"; do
        ln -s /tmp "$link"
        refuses 'Linked installation path' "install-host.sh refuses a linked $link" host "$pay/host-a"
        rm "$link"
    done
    local saved
    saved=$(getent passwd poe-rooms)
    sed -i '/^poe-rooms:/d' /etc/passwd
    refuses 'Missing poe-rooms account; run install.sh first' 'install-host.sh requires the poe-rooms account' host "$pay/host-a"
    printf '%s\n' "${saved%:*}:/bin/bash" >> /etc/passwd
    refuses 'Unexpected poe-rooms account' 'install-host.sh refuses a poe-rooms account with a login shell' host "$pay/host-a"
    sed -i '/^poe-rooms:/d' /etc/passwd
    IFS=: read -r name x _ _ gecos home shell <<< "$saved"
    printf '%s\n' "$name:$x:0:0:$gecos:$home:$shell" >> /etc/passwd
    refuses 'Unexpected poe-rooms account' 'install-host.sh refuses a poe-rooms account with UID 0' host "$pay/host-a"
    sed -i '/^poe-rooms:/d' /etc/passwd
    printf '%s\n' "$saved" >> /etc/passwd
    mv "$sysusers" "$W/sysusers"
    refuses 'Unexpected poe-rooms account' 'install-host.sh refuses an account without the installer sysusers file' host "$pay/host-a"
    mv "$W/sysusers" "$sysusers"
}

s_host_install() {
    install_worker
    refuses 'Published host failed its self-check; nothing changed' 'install-host.sh refuses a host that cannot start' host "$pay/host-broken"
    refuses 'Published host failed its self-check; nothing changed' 'install-host.sh refuses a host with another self-check banner' host "$pay/host-wrong-banner"
    refuses 'Published host failed its self-check; nothing changed' 'install-host.sh refuses a host whose self-check prints the banner but fails' host "$pay/host-banner-fails"
    refuses 'Published host digest mismatch' 'install-host.sh refuses a wrong host digest' host "$pay/host-a" "$(sum "$pay/host-b")"
    install_host 'install-host.sh self-checks the payload as poe-rooms with no privileges and an empty environment, then installs'
    local uid gid
    uid=$(id -u poe-rooms); gid=$(id -g poe-rooms)
    cmp -s "$pay/host-a" "$dest/host" && [[ $(stat -c '%u:%g:%a' "$dest/host") == 0:0:755 && $(stat -c '%u:%g:%a' "$hunit") == 0:0:644 &&
        $(stat -c '%u:%g:%a' "$state_dir") == "$uid:$gid:700" && -f $dest/.host-owned-v1 ]] ||
        fail 'install-host.sh installs the host, its unit and a private state directory'
    pass 'install-host.sh installs the host 0755, its unit 0644 and a 0700 poe-rooms state directory'
    grep -Fxq 'User=poe-rooms' "$hunit" && grep -Fxq 'CapabilityBoundingSet=' "$hunit" && grep -Fxq 'IPAddressDeny=any' "$hunit" &&
        grep -Fxq 'IPAddressAllow=localhost' "$hunit" && grep -Fxq 'NoNewPrivileges=yes' "$hunit" || fail 'install-host.sh unit is unprivileged and loopback only'
    pass 'install-host.sh unit runs as poe-rooms with no capabilities, no_new_privs and the loopback IP filter'
    grep -Fxq "systemd-analyze verify $hunit" "$ctl/calls" && grep -Fxq 'systemctl enable poe-rooms-host.service' "$ctl/calls" &&
        grep -Fxq 'systemctl try-restart poe-rooms-host.service' "$ctl/calls" || fail 'install-host.sh verifies, enables and restarts the unit'
    pass 'install-host.sh verifies the unit, enables it and restarts a running host'
    local before
    before=$(snapshot)
    : > "$ctl/calls"
    succeeds "$host_same" 'install-host.sh reruns the installed release as a no-op' host "$pay/host-a"
    [[ $(snapshot) == "$before" && ! -s $ctl/calls ]] || fail 'install-host.sh rerun changes nothing and restarts nothing'
    pass 'install-host.sh rerun changes nothing and restarts nothing'
    succeeds "$host_ok" 'install-host.sh upgrades to release B' host "$pay/host-b"
    cmp -s "$pay/host-b" "$dest/host" && cmp -s "$pay/host-a" "$dest/.rollback/host" && cmp -s "$hunit" "$dest/.rollback/poe-rooms-host.service" &&
        [[ $(stat -c '%u:%g:%a' "$dest/.rollback") == 0:0:700 ]] || fail 'install-host.sh upgrade keeps release A for rollback'
    pass 'install-host.sh upgrade keeps exactly release A in a root-only rollback directory'
    : > "$ctl/calls"
    succeeds "$rolled" 'install-host.sh --rollback restores release A' host --rollback
    cmp -s "$pay/host-a" "$dest/host" && [[ ! -e $dest/.rollback ]] && grep -Fxq 'systemctl try-restart poe-rooms-host.service' "$ctl/calls" ||
        fail 'install-host.sh rollback restores A, drops the rollback copy and restarts a running host'
    pass 'install-host.sh rollback restores A, drops the rollback copy and restarts a running host'
    refuses 'No previous host release to roll back to' 'install-host.sh refuses a second rollback' host --rollback
    [[ -z $(find "$dest" -name '.host.*') && -z $(find /run -maxdepth 1 -name '.poe-rooms-host.*') ]] || fail 'install-host.sh leaves no staging files'
    pass 'install-host.sh leaves no staging files'
}

s_host_existing() {
    install_worker
    install_host
    cp -p "$hunit" "$W/unit"
    printf '# administrator edit\n' >> "$hunit"
    refuses 'Existing poe-rooms-host.service differs; inspect it before reinstalling' 'install-host.sh refuses an edited host unit' host "$pay/host-b"
    cp -p "$W/unit" "$hunit"
    chmod 0664 "$hunit"
    refuses 'Existing poe-rooms-host.service differs; inspect it before reinstalling' 'install-host.sh refuses a group-writable host unit' host "$pay/host-b"
    chmod 0644 "$hunit"
    chown 65534 "$hunit"
    refuses 'Existing poe-rooms-host.service differs; inspect it before reinstalling' 'install-host.sh refuses a host unit owned by another account' host "$pay/host-b"
    chown 0 "$hunit"
    fifo_refuses "$hunit" "$W/unit" 'Existing poe-rooms-host.service differs; inspect it before reinstalling' 'install-host.sh refuses a pipe that serves the identical host unit' host
    cp -p "$W/unit" "$hunit"
    rm "$dest/.host-owned-v1"
    refuses 'Existing poe-rooms-host.service is not installer-owned' 'install-host.sh refuses a host unit it did not install' host "$pay/host-b"
    : > "$dest/.host-owned-v1"
    chmod 0750 "$state_dir"
    refuses 'Existing /var/lib/poe-rooms is not private to poe-rooms' 'install-host.sh refuses a group-readable state directory' host "$pay/host-b"
    chmod 0700 "$state_dir"
    chown root "$state_dir"
    refuses 'Existing /var/lib/poe-rooms is not private to poe-rooms' 'install-host.sh refuses a state directory owned by another account' host "$pay/host-b"
    chown poe-rooms "$state_dir"
    chgrp root "$state_dir"
    refuses 'Existing /var/lib/poe-rooms is not private to poe-rooms' 'install-host.sh refuses a state directory with another group' host "$pay/host-b"
    chgrp poe-rooms "$state_dir"
    rm -r "$state_dir"
    : > "$state_dir"
    refuses 'Existing /var/lib/poe-rooms is not private to poe-rooms' 'install-host.sh refuses a file in place of the state directory' host "$pay/host-b"
    chown poe-rooms:poe-rooms "$state_dir"
    chmod 0700 "$state_dir"
    refuses 'Existing /var/lib/poe-rooms is not private to poe-rooms' 'install-host.sh refuses a poe-rooms 0700 file in place of the state directory' host "$pay/host-b"
}

# The unit from before the 15-minute stop limit is the installer's own too. The digest pins it to the text that release wrote.
s_host_previous_unit() {
    install_worker
    install_host
    succeeds "$host_ok" 'install-host.sh upgrades to release B' host "$pay/host-b"
    cp -p "$hunit" "$W/current"
    sed -i -e "/^# The host's own bounds: /d" -e 's/^TimeoutStopSec=15min$/TimeoutStopSec=60s/' "$hunit"
    cp -p "$hunit" "$W/previous"
    [[ $(sum "$hunit") == 72b2688923078c6100e3a49d40bfa562cb173bb5c4ecfd5e6625b8ed6f940bee ]] || fail 'the previous host unit is the text that its release installed'
    : > "$ctl/verify-fails"
    refuses_late 'Installed host failed verification; the previous release was restored' 'install-host.sh restores a host with the previous unit when its upgrade fails verification' host "$pay/host-a"
    cmp -s "$pay/host-b" "$dest/host" && cmp -s "$W/previous" "$hunit" || fail 'install-host.sh restores release B and its own unit, not an older rollback copy'
    pass 'install-host.sh restores release B and its own unit, not an older rollback copy'
    rm "$ctl/verify-fails"
    succeeds "$host_ok" 'install-host.sh upgrades a host with the previous unit in place' host "$pay/host-a"
    cmp -s "$pay/host-a" "$dest/host" && cmp -s "$W/current" "$hunit" && cmp -s "$pay/host-b" "$dest/.rollback/host" &&
        cmp -s "$W/previous" "$dest/.rollback/poe-rooms-host.service" || fail 'install-host.sh keeps the replaced release with its previous unit'
    pass 'install-host.sh keeps the replaced release with its previous unit'
    succeeds "$rolled" 'install-host.sh --rollback returns to the release with the previous unit' host --rollback
    cmp -s "$pay/host-b" "$dest/host" && cmp -s "$W/previous" "$hunit" || fail 'install-host.sh rollback restores release B with the previous unit'
    pass 'install-host.sh rollback restores release B with the previous unit'
    succeeds "$host_ok" 'install-host.sh replaces the previous unit when the same release is installed again' host "$pay/host-b"
    cmp -s "$W/current" "$hunit" || fail 'install-host.sh installs the current unit for the same release'
    pass 'install-host.sh installs the current unit for the same release'
    cp -p "$W/previous" "$hunit"
    printf '# administrator edit\n' >> "$hunit"
    refuses 'Existing poe-rooms-host.service differs; inspect it before reinstalling' 'install-host.sh refuses an edited previous unit' host "$pay/host-a"
}

s_host_rollback() {
    install_worker
    refuses 'No previous host release to roll back to' 'install-host.sh refuses rollback with nothing installed' host --rollback
    install_host
    succeeds "$host_ok" 'install-host.sh upgrades to release B' host "$pay/host-b"
    cp -p "$dest/.rollback/host" "$W/host-a"
    cp "$pay/host-broken" "$dest/.rollback/host"
    refuses 'Previous host release failed its self-check; nothing changed' 'install-host.sh refuses to roll back to a release that cannot start' host --rollback
    cp -p "$W/host-a" "$dest/.rollback/host"
    mv "$dest/.rollback/poe-rooms-host.service" "$W/unit"
    refuses 'No previous host release to roll back to' 'install-host.sh refuses a rollback copy without its unit' host --rollback
    mv "$W/unit" "$dest/.rollback/poe-rooms-host.service"
    mv "$dest/.rollback/host" "$W/host-a"
    refuses 'No previous host release to roll back to' 'install-host.sh refuses a rollback copy without its host' host --rollback
}

s_host_verification() {
    install_worker
    : > "$ctl/verify-fails"
    refuses_late 'Installed host failed verification and was removed' 'install-host.sh removes a first release that fails verification' host "$pay/host-a"
    [[ ! -e $dest/host && ! -e $hunit ]] || fail 'install-host.sh leaves no failed first release'
    pass 'install-host.sh leaves no failed first release'
    rm "$ctl/verify-fails"
    install_host
    : > "$ctl/verify-fails"
    refuses_late 'Installed host failed verification; the previous release was restored' 'install-host.sh restores the previous release when an upgrade fails verification' host "$pay/host-b"
    cmp -s "$pay/host-a" "$dest/host" && [[ ! -e $dest/.rollback ]] || fail 'install-host.sh automatic rollback restores release A'
    pass 'install-host.sh automatic rollback restores release A'
    rm "$ctl/verify-fails"
    rm -f /tmp/.poe-check-once
    refuses_late 'Installed host failed verification; the previous release was restored' 'install-host.sh checks the installed copy again after installing it' host "$pay/host-once"
    cmp -s "$pay/host-a" "$dest/host" || fail 'install-host.sh restores release A when the installed copy fails its second self-check'
    pass 'install-host.sh restores release A when the installed copy fails its second self-check'
}

# ---------------------------------------------------------------- driver

if [[ ${1:-} == --scenario ]]; then
    # setup shadows /usr, /etc, /var, /run, /opt and /tmp: only ever inside the driver's private mount namespace.
    [[ ${POE_INSTALLER_CHECK_NAMESPACE:-} == 1 && $(readlink /proc/self/ns/mnt) != "$(readlink /proc/1/ns/mnt)" ]] ||
        { echo 'Refusing --scenario outside the private mount namespace the driver creates' >&2; exit 2; }
    installers=$POE_INSTALLERS
    scenario=$2
    trap 'rm -f -- /tmp/.poe-check-once' EXIT
    setup
    "$scenario"
    printf 'SCENARIO-PASSED %s %d\n' "$scenario" "$passed"
    exit 0
fi

[[ $EUID == 0 && $# -le 1 ]] || { echo 'Usage as root: installer-checks.sh [installer-directory]' >&2; exit 2; }
installers=$(realpath -e -- "${1:-$here/../../install/linux}")
[[ -f $installers/install.sh && -f $installers/install-host.sh ]] || { echo "No installers in $installers" >&2; exit 2; }
total=0
count=0
for scenario in $(declare -F | awk '$3 ~ /^s_/ { print $3 }'); do
    log=$(POE_INSTALLERS=$installers POE_INSTALLER_CHECK_NAMESPACE=1 unshare --mount --propagation private bash "${BASH_SOURCE[0]}" --scenario "$scenario" 2>&1) || {
        printf '%s\n' "$log"
        printf 'FAIL installer scenario %s\n' "$scenario"
        exit 1
    }
    printf '%s\n' "$log" | grep '^PASS '
    n=$(printf '%s\n' "$log" | awk '$1 == "SCENARIO-PASSED" { print $3 }')
    total=$((total + n))
    count=$((count + 1))
done
printf 'Installer guard checks: %d scenarios, %d checks passed\n' "$count" "$total"
