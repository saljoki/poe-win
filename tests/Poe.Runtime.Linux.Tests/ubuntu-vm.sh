#!/usr/bin/env bash
# Run on an Ubuntu 24.04 x64 build host. The guest has no network interface.
set -euo pipefail
umask 077

fail() {
    last_rc=1
    last_line=${BASH_LINENO[0]:-0}
    last_cmd="fail: $*"
    printf '%s\n' "$*" >&2
    exit 1
}

verify_two_boot_console() {
    local console_file=$1
    awk '
        { sub(/\r$/, "") }
        /POE_C10_GUEST_FAILURE/ { failed=1; if (failure_line == "") failure_line=$0 }
        /^POE_C10_INSTALLER_RERUN_PASSED$/ { if (stage != 0) failed=1; stage=1 }
        /^POE_C21_HOST_INSTALLER_PASSED$/ { if (stage != 1 || host != 0) failed=1; host=1 }
        /^POE_C21_HOST_FIRST_BOOT_PASSED$/ { if (stage != 2 || host != 1) failed=1; host=2 }
        /^POE_C21_HOST_SECOND_BOOT_PASSED$/ { if (stage != 4 || host != 2) failed=1; host=3 }
        /^Ubuntu [^;]+; kernel .*; systemd .*; boot [[:xdigit:]-]+$/ {
            if (stage == 1) { first=$NF; stage=2 }
            else if (stage == 3 && $NF != first) { second=$NF; stage=4 }
            else failed=1
        }
        /^POE_C10_READY_TO_REBOOT$/ { if (stage != 2) failed=1; stage=3 }
        /^POE_C10_SECOND_BOOT_PASSED$/ { if (stage != 4) failed=1; stage=5 }
        END {
            if (failed || stage != 5 || host != 3) {
                if (failure_line != "") print failure_line > "/dev/stderr"
                printf "Missing or out-of-order guest boot evidence (reached stage %d/5, host stage %d/3)\n", stage+0, host+0 > "/dev/stderr"
                exit 1
            }
            printf "Verified ordered distinct guest boots with the host service: %s -> %s\n", first, second
        }
    ' "$console_file"
}

mode=${1:-}
if [[ $mode == --guest-setup || $mode == --guest-drill ]]; then
    # Only the VM constructed below gets this SMBIOS product and NoCloud data disk.
    [[ $EUID == 0 && $(cat /sys/class/dmi/id/product_name) == PoeC10OfflineDrill &&
       -e /dev/disk/by-label/cidata ]] || fail 'Refusing to run guest setup on this host'
    trap '' HUP
    # Prevent serial-getty@ttyS0 (Type=idle 5s timer + TTYVHangup=yes) from revoking
    # our /dev/ttyS0 stdout/stderr mid-run or corrupting serial markers on either boot.
    ln -snf /dev/null /etc/systemd/system/serial-getty@ttyS0.service
    systemctl stop --no-block serial-getty@ttyS0.service >/dev/null 2>&1 || true
    if [[ $mode == --guest-setup ]]; then
        # cloud-final.service runs after multi-user.target, so waiting for any in-flight
        # serial-getty@ttyS0 instance to stop cannot deadlock boot.
        systemctl stop serial-getty@ttyS0.service >/dev/null 2>&1 || true
    fi

    guest=/var/lib/poe-c10-test
    drill=/var/lib/poe-rooms-linux-drill
    binary=$guest/tests/Poe.Runtime.Linux.Tests
    rebooting=false
    last_rc=0
    last_line=0
    last_cmd=''

    sanitize_stream() {
        awk '
            /-----BEGIN .*PRIVATE KEY-----/ || /-----BEGIN SSH HOST KEY KEYS-----/ { skip=1; print "[redacted key material]"; next }
            /-----END .*PRIVATE KEY-----/ || /-----END SSH HOST KEY KEYS-----/ { skip=0; next }
            skip { next }
            /synthetic credential fixture/ { print "[redacted canary fixture]"; next }
            /POE_C(10_INSTALLER_RERUN_PASSED|10_READY_TO_REBOOT|10_SECOND_BOOT_PASSED|21_HOST_[A-Z_]+_PASSED)/ { next }
            { print }
        '
    }

    emit_sanitized_diagnostics() {
        echo "POE_C10_FAILURE_DIAGNOSTICS_BEGIN mode=$mode"
        echo "--- systemctl failed units ---"
        systemctl --failed --no-pager --no-legend 2>&1 | head -n 20 || true
        echo "--- unit states ---"
        systemctl show -p LoadState -p ActiveState -p SubState -p Result \
            serial-getty@ttyS0.service poe-c10-drill.service cloud-final.service 2>&1 || true
        if [[ -f $guest/refusal ]]; then
            echo "--- installer refusal ---"
            head -n 20 "$guest/refusal" 2>&1 | sanitize_stream || true
        fi
        if [[ -f /var/log/cloud-init-output.log ]]; then
            echo "--- cloud-init-output.log (tail) ---"
            tail -n 30 /var/log/cloud-init-output.log 2>&1 | sanitize_stream || true
        fi
        if [[ -f /var/log/cloud-init.log ]]; then
            echo "--- cloud-init.log warnings/errors (tail) ---"
            grep -E 'WARNING|ERROR|CRITICAL|Traceback|Failed' /var/log/cloud-init.log 2>&1 | tail -n 30 | sanitize_stream || true
        fi
        echo "--- journal (poe-c10-drill / cloud-final) ---"
        journalctl -b --no-pager -n 40 -u poe-c10-drill.service -u cloud-final.service 2>&1 | sanitize_stream || true
        echo "--- journal (poe-rooms host / launcher) ---"
        journalctl -b --no-pager -n 60 -u poe-rooms-host.service -u poe-rooms-launcher.service -u poe-rooms-launcher.socket 2>&1 | sanitize_stream || true
        echo "POE_C10_FAILURE_DIAGNOSTICS_END"
    }

    on_err() {
        last_rc=$?
        last_line=${BASH_LINENO[0]:-0}
        last_cmd=${BASH_COMMAND:-unknown}
    }

    on_exit() {
        local status=$?
        set +e
        trap - ERR EXIT
        if [[ $rebooting == true ]]; then
            return 0
        fi
        if (( status != 0 )); then
            local rc=$last_rc
            if (( rc == 0 )); then rc=$status; fi
            : > /run/poe-c10-failure-reported 2>/dev/null || true
            # Open a fresh /dev/ttyS0 descriptor so a revoked fd can never suppress
            # the failure marker or prevent poweroff.
            {
                printf 'POE_C10_GUEST_FAILURE mode=%s line=%s status=%s command=%s\n' \
                    "$mode" "$last_line" "$rc" "${last_cmd:-unknown}"
                emit_sanitized_diagnostics
            } >/dev/ttyS0 2>&1 || true
            sync || true
            systemctl --no-block poweroff >/dev/null 2>&1 || poweroff -f >/dev/null 2>&1 || true
        fi
    }

    set -E
    trap on_err ERR
    trap on_exit EXIT
    exec >/dev/ttyS0 2>&1

    if [[ $mode == --guest-setup ]]; then
        seed=/run/poe-c10-seed
        install -d -m 0700 "$guest" "$drill"
        (cd "$seed/packages" && sha256sum --check --strict "$seed/packages.sha256")
        (cd "$seed" && sha256sum --check --strict "$seed/payload.sha256")
        export DEBIAN_FRONTEND=noninteractive
        dpkg -i "$seed"/packages/*.deb
        tar --no-same-owner --no-same-permissions -xf "$seed/payload.tar" -C "$guest"
        install -m 0700 "$seed/runner.sh" "$guest/runner.sh"
        install -m 0600 /dev/null "$drill/disposable-only"
        printf 'synthetic credential fixture\n' > "$drill/credential.canary"
        printf 'synthetic public mount fixture\n' > /srv/poe-rooms-linux-public.canary
        chmod 0644 /srv/poe-rooms-linux-public.canary
        if [[ -f $seed/inject-setup-failure ]]; then
            sh -c 'exit 42' poe_c10_deliberate_setup_failure
        fi
        [[ $(cat /sys/module/apparmor/parameters/enabled) == Y && -f /sys/fs/cgroup/cgroup.controllers ]]
        installer=$guest/install/install.sh
        worker=$guest/worker/Poe.Runtime.Linux
        profile=/etc/apparmor.d/poe-rooms-linux-fixture
        bash "$installer" "$worker"
        # A syntactically valid, incorrect digest must preserve the installed binary.
        if bash "$installer" "$worker" "$(printf '%064d' 0)" > "$guest/refusal" 2>&1; then fail 'Incorrect digest was accepted'; fi
        grep -Fx 'Published worker digest mismatch' "$guest/refusal"
        cmp "$worker" /usr/lib/poe-rooms-linux/worker
        cp -p "$profile" "$guest/canonical-profile"
        printf '\n# synthetic administrator customization\n' >> "$profile"
        cp -p "$profile" "$guest/edited-profile"
        if bash "$installer" "$worker" > "$guest/refusal" 2>&1; then fail 'Customized AppArmor policy was replaced'; fi
        grep -Fx 'Existing AppArmor policy differs; inspect it before reinstalling' "$guest/refusal"
        cmp "$guest/edited-profile" "$profile"
        cp -p "$guest/canonical-profile" "$profile"
        bash "$installer" "$worker"
        echo POE_C10_INSTALLER_RERUN_PASSED
        hinstaller=$guest/install/install-host.sh
        host_a=$guest/host-a/Poe.Host.Linux
        host_b=$guest/host-b/Poe.Host.Linux
        installed=/usr/lib/poe-rooms-linux/host
        unit=/usr/lib/systemd/system/poe-rooms-host.service
        ! cmp -s "$host_a" "$host_b" || fail 'The two host releases are identical'
        bash "$hinstaller" "$host_a"
        cmp "$host_a" "$installed"
        [[ $(stat -c '%U:%a' /var/lib/poe-rooms) == poe-rooms:700 && $(systemctl is-enabled poe-rooms-host.service) == enabled ]]
        bash "$hinstaller" "$host_a" > "$guest/rerun" 2>&1
        grep -Fx 'Rooms host release already installed; nothing changed.' "$guest/rerun"
        if bash "$hinstaller" "$host_b" "$(printf '%064d' 0)" > "$guest/refusal" 2>&1; then fail 'Incorrect host digest was accepted'; fi
        grep -Fx 'Published host digest mismatch' "$guest/refusal"
        cmp "$host_a" "$installed"
        install -m 0700 /bin/false "$guest/broken-host"
        if bash "$hinstaller" "$guest/broken-host" > "$guest/refusal" 2>&1; then fail 'A host that cannot start was installed'; fi
        grep -Fx 'Published host failed its self-check; nothing changed' "$guest/refusal"
        cmp "$host_a" "$installed"
        bash "$hinstaller" "$host_b"
        cmp "$host_b" "$installed"
        bash "$hinstaller" --rollback
        cmp "$host_a" "$installed"
        if bash "$hinstaller" --rollback > "$guest/refusal" 2>&1; then fail 'A second rollback was accepted'; fi
        grep -Fx 'No previous host release to roll back to' "$guest/refusal"
        cp -p "$unit" "$guest/canonical-unit"
        printf '\n# synthetic administrator customization\n' >> "$unit"
        if bash "$hinstaller" "$host_b" > "$guest/refusal" 2>&1; then fail 'Customized host unit was replaced'; fi
        grep -Fx 'Existing poe-rooms-host.service differs; inspect it before reinstalling' "$guest/refusal"
        cmp "$host_a" "$installed"
        cp -p "$guest/canonical-unit" "$unit"
        systemctl daemon-reload
        "$binary" --provision-host
        echo POE_C21_HOST_INSTALLER_PASSED
        cat > /etc/systemd/system/poe-c10-drill.service <<UNIT
[Unit]
Description=Disposable offline Rooms boundary drill
After=local-fs.target
FailureAction=poweroff
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/bash $guest/runner.sh --guest-drill
TimeoutStartSec=15min
[Install]
WantedBy=multi-user.target
UNIT
        systemctl daemon-reload
        systemctl enable poe-c10-drill.service
        systemctl start --no-block poe-c10-drill.service
    else
        echo "Ubuntu $(. /etc/os-release; echo "$VERSION_ID"); kernel $(uname -r); systemd $(systemctl --version | head -n 1); boot $(cat /proc/sys/kernel/random/boot_id)"
        if [[ -f $guest/first-boot ]]; then
            [[ $(cat "$guest/first-boot") != "$(cat /proc/sys/kernel/random/boot_id)" ]]
            "$binary" --after-reboot
            "$binary" --host-second-boot || fail 'Host drill failed on second boot'
            echo POE_C21_HOST_SECOND_BOOT_PASSED
            echo POE_C10_SECOND_BOOT_PASSED
            systemctl --no-block poweroff
        else
            cat /proc/sys/kernel/random/boot_id > "$guest/first-boot"
            if ! "$binary" --native; then
                # Report residual test units and zombies while the failing boot is still live.
                for group in /sys/fs/cgroup/system.slice/poe-rooms-turn-*.service; do
                    if [[ -d $group ]]; then
                        printf 'Remaining cgroup: %s\n' "$group"
                        cat "$group/cgroup.events" "$group/cgroup.procs" || true
                    fi
                done
                ps -eo pid,ppid,stat,user:16,unit,comm | awk 'NR == 1 || $3 ~ /^Z/ || /poe-rooms-turn-/'
                "$binary" --diagnose-unit || true
                journalctl -b --no-pager -n 80 -u 'poe-rooms-turn-*' || true
                fail 'Native drill failed on first boot'
            fi
            "$binary" --host-first-boot || fail 'Host drill failed on first boot'
            echo POE_C21_HOST_FIRST_BOOT_PASSED
            "$binary" --before-reboot > "$guest/before-reboot.log" 2>&1 &
            pending=$!
            ready=false
            for ((i=0; i<240; i++)); do
                if grep -qx 'POE_C10_READY_TO_REBOOT' "$guest/before-reboot.log"; then ready=true; break; fi
                if ! kill -0 "$pending" 2>/dev/null; then break; fi
                sleep 0.5
            done
            cat "$guest/before-reboot.log"
            [[ $ready == true ]] && kill -0 "$pending" || fail 'Claim did not remain live for reboot'
            sync
            rebooting=true
            systemctl --no-block reboot
            # The service and its live claim remain until systemd stops the service at shutdown.
            wait "$pending" || true
        fi
    fi
    exit 0
fi

test_setup_failure=false
if [[ $# == 1 && $1 == --test-setup-failure ]]; then
    test_setup_failure=true
elif [[ $# != 0 ]]; then
    fail 'Usage: bash tests/Poe.Runtime.Linux.Tests/ubuntu-vm.sh [--test-setup-failure]'
fi
[[ $(uname -m) == x86_64 ]] && grep -qx 'ID=ubuntu' /etc/os-release &&
    grep -qx 'VERSION_ID="24.04"' /etc/os-release || fail 'Ubuntu 24.04 x64 build host required'
root=$(realpath -- "$(dirname -- "$0")/../..")
[[ -f $root/src/Poe.Runtime.Linux/Poe.Runtime.Linux.csproj && -f $root/install/linux/install.sh ]] || fail 'C10 source tree required'
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/publish/worker" "$work/publish/tests" "$work/publish/host-a" "$work/publish/host-b" "$work/seed/packages"
dotnet publish "$root/src/Poe.Runtime.Linux" -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o "$work/publish/worker"
dotnet publish "$root/tests/Poe.Runtime.Linux.Tests" -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=false -o "$work/publish/tests"
# Two host releases that differ only in version, for the upgrade and rollback drill.
for release in a:1.0.0 b:1.0.1; do
    dotnet publish "$root/src/Poe.Host.Linux" -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true \
        -p:Version=${release#*:} -o "$work/publish/host-${release%%:*}"
done
cp -a "$root/install/linux" "$work/publish/install"
tar -C "$work/publish" -cf "$work/seed/payload.tar" worker tests install host-a host-b
cp -- "$0" "$work/seed/runner.sh"
if [[ $test_setup_failure == true ]]; then
    printf 'deliberate-setup-failure\n' > "$work/seed/inject-setup-failure"
    (cd "$work/seed" && sha256sum -- payload.tar runner.sh inject-setup-failure > payload.sha256)
else
    (cd "$work/seed" && sha256sum -- payload.tar runner.sh > payload.sha256)
fi
(
    cd "$work/seed/packages"
    apt-get download bubblewrap apparmor libapparmor1
    mapfile -t debs < <(ls -1 -- *.deb | LC_ALL=C sort)
    (( ${#debs[@]} == 3 )) || fail "Expected 3 downloaded .deb packages, found ${#debs[@]}"
    expected_pkgs=(apparmor bubblewrap libapparmor1)
    for idx in "${!expected_pkgs[@]}"; do
        deb=${debs[$idx]}
        pkg=$(dpkg-deb -f "$deb" Package)
        ver=$(dpkg-deb -f "$deb" Version)
        arch=$(dpkg-deb -f "$deb" Architecture)
        [[ $pkg == "${expected_pkgs[$idx]}" && $arch == amd64 ]] ||
            fail "Unexpected package artifact: $deb ($pkg/$arch)"
        printf 'Verified guest package: %s %s (%s)\n' "$pkg" "$ver" "$deb"
    done
    sha256sum -- "${debs[@]}" > ../packages.sha256
    cat ../packages.sha256
)
cat > "$work/seed/meta-data" <<'META'
instance-id: poe-c10-disposable
local-hostname: poe-c10-disposable
META
cat > "$work/seed/user-data" <<'CLOUD'
#cloud-config
users: []
ssh_pwauth: false
disable_root: true
bootcmd:
  - [ln, -snf, /dev/null, /etc/systemd/system/serial-getty@ttyS0.service]
  - [systemctl, --no-block, stop, serial-getty@ttyS0.service]
runcmd:
  - |
    set -u
    trap '' HUP
    if (
      mkdir -p /run/poe-c10-seed &&
      mount -o ro,nosuid,nodev /dev/disk/by-label/cidata /run/poe-c10-seed &&
      bash /run/poe-c10-seed/runner.sh --guest-setup
    ); then
      :
    else
      rc=$?
      if [ ! -f /run/poe-c10-failure-reported ]; then
        {
          printf 'POE_C10_GUEST_FAILURE mode=runcmd line=0 status=%s command=guest-setup-entry\n' "$rc"
          echo "POE_C10_FAILURE_DIAGNOSTICS_BEGIN mode=runcmd"
          tail -n 30 /var/log/cloud-init-output.log 2>&1 | awk '
            /-----BEGIN .*PRIVATE KEY-----/ || /-----BEGIN SSH HOST KEY KEYS-----/ { skip=1; print "[redacted key material]"; next }
            /-----END .*PRIVATE KEY-----/ || /-----END SSH HOST KEY KEYS-----/ { skip=0; next }
            skip { next }
            /synthetic credential fixture/ { print "[redacted canary fixture]"; next }
            /POE_C(10_INSTALLER_RERUN_PASSED|10_READY_TO_REBOOT|10_SECOND_BOOT_PASSED|21_HOST_[A-Z_]+_PASSED)/ { next }
            { print }
          ' || true
          echo "POE_C10_FAILURE_DIAGNOSTICS_END"
        } >/dev/ttyS0 2>&1 || true
      fi
      sync || true
      systemctl --no-block poweroff >/dev/null 2>&1 || poweroff -f >/dev/null 2>&1 || true
      exit "$rc"
    fi
CLOUD
cat > "$work/seed/network-config" <<'NET'
version: 2
ethernets: {}
NET
genisoimage -quiet -output "$work/seed.iso" -volid cidata -joliet -rock "$work/seed"
base=https://cloud-images.ubuntu.com/releases/noble/release
image=ubuntu-24.04-server-cloudimg-amd64.img
for file in SHA256SUMS SHA256SUMS.gpg "$image"; do
    curl --fail --show-error --silent --location --retry 3 --output "$work/$file" "$base/$file"
done
(cd "$work" && gpgv --keyring /usr/share/keyrings/ubuntu-cloudimage-keyring.gpg SHA256SUMS.gpg SHA256SUMS &&
    awk -v image="$image" '$2 == image || $2 == "*"image { print }' SHA256SUMS > image.sha256 &&
    [[ $(wc -l < image.sha256) == 1 ]] && sha256sum --check --strict image.sha256 &&
    printf 'Verified cloud image digest: %s\n' "$(cat image.sha256)")
qemu-img create -q -f qcow2 -F qcow2 -b "$work/$image" "$work/guest.qcow2" 8G
accel=tcg
cpu=max
if [[ -r /dev/kvm && -w /dev/kvm ]]; then accel=kvm; cpu=host; fi
echo "Disposable guest accelerator $accel; no guest network"
vm_timeout=30m
if [[ $test_setup_failure == true ]]; then
    vm_timeout=10m
fi
# A guest reboot resets this virtual machine. Its KVM handle and disk stay open until
# --after-reboot powers it off, so the host need not acquire /dev/kvm a second time.
qemu_status=0
timeout --kill-after=10s "$vm_timeout" qemu-system-x86_64 -accel "$accel" -cpu "$cpu" -smp 2 -m 3072 \
    -smbios type=1,product=PoeC10OfflineDrill -display none -serial stdio -monitor none -nic none \
    -drive "if=virtio,format=qcow2,file=$work/guest.qcow2" -cdrom "$work/seed.iso" \
    | tee "$work/console" || qemu_status=$?

if [[ $test_setup_failure == true ]]; then
    if (( qemu_status != 0 )); then
        fail "Deliberate setup failure did not power off cleanly (qemu_status=$qemu_status)"
    fi
    if verify_two_boot_console "$work/console" >/dev/null 2>&1; then
        fail 'Normal two-boot verifier unexpectedly accepted a deliberately failed setup'
    fi
    awk '
        { sub(/\r$/, "") }
        /^POE_C10_GUEST_FAILURE mode=--guest-setup line=[0-9]+ status=42 command=sh -c '\''exit 42'\'' poe_c10_deliberate_setup_failure$/ { saw_failure=1 }
        /^POE_C10_FAILURE_DIAGNOSTICS_BEGIN mode=--guest-setup$/ { saw_diag_begin=1 }
        /^POE_C10_FAILURE_DIAGNOSTICS_END$/ { saw_diag_end=1 }
        /POE_C(10_INSTALLER_RERUN_PASSED|10_READY_TO_REBOOT|10_SECOND_BOOT_PASSED|21_HOST_[A-Z_]+_PASSED)/ { saw_pass_marker=1 }
        /synthetic credential fixture/ { saw_canary=1 }
        END {
            if (!saw_failure || !saw_diag_begin || !saw_diag_end || saw_pass_marker || saw_canary) {
                printf "Deliberate setup failure check failed (failure=%d diag_begin=%d diag_end=%d pass_marker=%d canary=%d)\n",
                    saw_failure+0, saw_diag_begin+0, saw_diag_end+0, saw_pass_marker+0, saw_canary+0 > "/dev/stderr"
                exit 1
            }
        }
    ' "$work/console"
    echo POE_C10_SETUP_FAILURE_DRILL_PASSED
    exit 0
fi

if (( qemu_status != 0 )); then
    verify_two_boot_console "$work/console" || true
    fail "Disposable guest VM exited with status $qemu_status"
fi
verify_two_boot_console "$work/console"
