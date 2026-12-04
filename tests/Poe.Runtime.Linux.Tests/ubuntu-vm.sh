#!/usr/bin/env bash
# Run on an Ubuntu 24.04 x64 build host. The guest has no network interface.
set -euo pipefail
umask 077

fail() { printf '%s\n' "$*" >&2; exit 1; }

if [[ ${1:-} == --guest-setup || ${1:-} == --guest-drill ]]; then
    # Only the VM constructed below gets this SMBIOS product and NoCloud data disk.
    [[ $EUID == 0 && $(cat /sys/class/dmi/id/product_name) == PoeC10OfflineDrill &&
       -e /dev/disk/by-label/cidata ]] || fail 'Refusing to run guest setup on this host'
    exec >/dev/ttyS0 2>&1
    trap 'status=$?; if (( status != 0 )); then echo "POE_C10_GUEST_FAILURE status=$status"; systemctl --no-block poweroff || true; fi' EXIT
    guest=/var/lib/poe-c10-test
    drill=/var/lib/poe-rooms-linux-drill
    binary=$guest/tests/Poe.Runtime.Linux.Tests
    if [[ $1 == --guest-setup ]]; then
        seed=/run/poe-c10-seed
        install -d -m 0700 "$guest" "$drill"
        export DEBIAN_FRONTEND=noninteractive
        dpkg -i "$seed"/packages/*.deb
        tar --no-same-owner --no-same-permissions -xf "$seed/payload.tar" -C "$guest"
        install -m 0700 "$seed/runner.sh" "$guest/runner.sh"
        install -m 0600 /dev/null "$drill/disposable-only"
        printf 'synthetic credential fixture\n' > "$drill/credential.canary"
        printf 'synthetic public mount fixture\n' > /srv/poe-rooms-linux-public.canary
        chmod 0644 /srv/poe-rooms-linux-public.canary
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
        cat > /etc/systemd/system/poe-c10-drill.service <<UNIT
[Unit]
Description=Disposable offline Rooms boundary drill
After=local-fs.target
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
                exit 1
            fi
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
            systemctl --no-block reboot
            # The service and its live claim remain until systemd stops the service at shutdown.
            wait "$pending" || true
        fi
    fi
    exit 0
fi

[[ $# == 0 ]] || fail 'Usage: bash tests/Poe.Runtime.Linux.Tests/ubuntu-vm.sh'
[[ $(uname -m) == x86_64 ]] && grep -qx 'ID=ubuntu' /etc/os-release &&
    grep -qx 'VERSION_ID="24.04"' /etc/os-release || fail 'Ubuntu 24.04 x64 build host required'
root=$(realpath -- "$(dirname -- "$0")/../..")
[[ -f $root/src/Poe.Runtime.Linux/Poe.Runtime.Linux.csproj && -f $root/install/linux/install.sh ]] || fail 'C10 source tree required'
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/publish/worker" "$work/publish/tests" "$work/seed/packages"
dotnet publish "$root/src/Poe.Runtime.Linux" -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o "$work/publish/worker"
dotnet publish "$root/tests/Poe.Runtime.Linux.Tests" -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=false -o "$work/publish/tests"
cp -a "$root/install/linux" "$work/publish/install"
tar -C "$work/publish" -cf "$work/seed/payload.tar" worker tests install
cp -- "$0" "$work/seed/runner.sh"
(cd "$work/seed/packages" && apt-get download bubblewrap apparmor libapparmor1)
cat > "$work/seed/meta-data" <<'META'
instance-id: poe-c10-disposable
local-hostname: poe-c10-disposable
META
cat > "$work/seed/user-data" <<'CLOUD'
#cloud-config
users: []
ssh_pwauth: false
disable_root: true
runcmd:
  - [mkdir, -p, /run/poe-c10-seed]
  - [mount, -o, 'ro,nosuid,nodev', /dev/disk/by-label/cidata, /run/poe-c10-seed]
  - [bash, /run/poe-c10-seed/runner.sh, --guest-setup]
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
    [[ $(wc -l < image.sha256) == 1 ]] && sha256sum --check --strict image.sha256)
qemu-img create -q -f qcow2 -F qcow2 -b "$work/$image" "$work/guest.qcow2" 8G
accel=tcg
cpu=max
if [[ -r /dev/kvm && -w /dev/kvm ]]; then accel=kvm; cpu=host; fi
echo "Disposable guest accelerator $accel; no guest network"
# A guest reboot resets this virtual machine. Its KVM handle and disk stay open until
# --after-reboot powers it off, so the host need not acquire /dev/kvm a second time.
timeout --kill-after=10s 30m qemu-system-x86_64 -accel "$accel" -cpu "$cpu" -smp 2 -m 3072 \
    -smbios type=1,product=PoeC10OfflineDrill -display none -serial stdio -monitor none -nic none \
    -drive "if=virtio,format=qcow2,file=$work/guest.qcow2" -cdrom "$work/seed.iso" \
    | tee "$work/console"
awk '
    { sub(/\r$/, "") }
    /POE_C10_GUEST_FAILURE/ { failed=1 }
    /^POE_C10_INSTALLER_RERUN_PASSED$/ { if (stage != 0) failed=1; stage=1 }
    /^Ubuntu [^;]+; kernel .*; systemd .*; boot [[:xdigit:]-]+$/ {
        if (stage == 1) { first=$NF; stage=2 }
        else if (stage == 3 && $NF != first) stage=4
        else failed=1
    }
    /^POE_C10_READY_TO_REBOOT$/ { if (stage != 2) failed=1; stage=3 }
    /^POE_C10_SECOND_BOOT_PASSED$/ { if (stage != 4) failed=1; stage=5 }
    END { if (failed || stage != 5) { print "Missing or out-of-order guest boot evidence" > "/dev/stderr"; exit 1 } }
' "$work/console"
