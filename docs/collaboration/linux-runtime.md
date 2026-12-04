# Ubuntu Rooms runtime

C10 implements the frozen Rooms v1 `ITurnLauncher` for an offline synthetic participant. The supported platform is Ubuntu 24.04 x86-64 with systemd, the unified cgroup hierarchy and bubblewrap. The host must opt in by constructing a launcher for one trusted room and agent registration. The Windows host and scheduled jobs use their existing entry points. [Issue #42](https://github.com/saljoki/poe-win/issues/42) · [Rooms contract](contracts.md) · [Threat model](security.md)

## Turn boundary

The coordinator supplies an enrolled `fixture.linux` registration with model `synthetic-v1` and binds it to the room. Each request must match that binding, the permitted entitlement, Roundtable mode and the enrolled capabilities. The only supported optional capability is a structured response. The fixed worker returns an assessment, peer reply or synthesis according to the turn purpose. Live provider executables and login profiles remain outside this enrollment.

Each invocation asks the system service manager to create a uniquely named transient unit with its own unprivileged dynamic user, no new privileges, an empty capability bounding set, a private network and control-group-wide process termination. The coordinator uses fixed executable paths and argument lists. Request bytes travel over pipes. The manager launches bubblewrap with an explicit user, PID, network, UTS, IPC and cgroup namespace. The private UTS namespace uses the fixed hostname `poe-room`. Nested user namespaces are disabled. The worker sees one executable, individual read-only Ubuntu runtime libraries, a read-only private proc filesystem, synthetic devices and a 16 MiB scratch tmpfs. Its temporary account, filesystem and command environment carry no provider, operator or publisher credentials.

Before accepting a request, the worker checks its UID, capabilities, network and filesystem view. After the worker signals readiness, the coordinator reads the actual turn cgroup controls. It requires at most 32 tasks, 256 MiB memory and zero swap. Missing controls refuse the turn. The coordinator sends a four-byte little-endian length followed by a frozen v1 envelope. It bounds both directions before allocation, rejects trailing output and waits for the worker's exit. The caller's cancellation and the earlier of its deadline or the 12-minute pilot limit bound the exchange. The unit also has an independent lifetime limit. Before dispatch, the coordinator opens the kernel kill handle for this specific turn cgroup. Cancellation kills the group and stops the unit. The coordinator checks that the kernel has removed the cgroup before it reports completion. If a successful worker’s cgroup is still present after five seconds of collection checks, the launcher drops the answer and returns `Unknown` with `runtime.cleanup_unverified` so the host can pause the room.

The privileged coordinator must authenticate its caller, select registrations server-side, apply room classification and credential screening, and acquire the durable turn claim before dispatch. C02 owns pause-on-recovery and exactly-once settlement. The fixture has no listener and installs no boot-time service. WSL, Windows interoperability and host drive mounts are outside this runtime's supported environment.

## Build, install and rollback

Publish with a .NET 10 SDK. Provision the Ubuntu packages `bubblewrap` and `apparmor` before installing. The target needs the published executable and Ubuntu's runtime libraries. It does not need the source checkout or a system-wide .NET SDK.

```sh
dotnet publish src/Poe.Runtime.Linux -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o out/linux-worker
sudo bash install/linux/install.sh /root/rooms-release/Poe.Runtime.Linux
```

Stage the reviewed installer and executable under administrator control. The example assumes the executable has been copied to the displayed path. For a worker in a mutable build directory, supply the independently trusted SHA-256 as a second argument. The installer copies the bytes privately, checks the staged digest, then publishes the executable under `/usr/lib/poe-rooms-linux`. On Ubuntu with AppArmor it loads a named profile permitting this unit to create its inner user namespace. This profile is embedded in the installer and has no executable-path attachment. The installer refuses to replace an unrelated directory or a customized policy. Rerunning the same release preserves administrator edits by refusing.

To roll back, stop admitting new turns, wait for the transient units to finish, and reinstall the previous trusted payload using its reviewed installer. To retire the fixture, remove its host enrollment. Once all its units are gone, the administrator can unload the installer-owned profile using `apparmor_parser -R /etc/apparmor.d/poe-rooms-linux-fixture` and remove that profile and the installer-owned worker directory. Room history remains with the coordinator.

## Reproduce the checks

```sh
dotnet run --project tests/Poe.Runtime.Linux.Tests -c Release
bash tests/Poe.Runtime.Linux.Tests/ubuntu-vm.sh
```

The portable suite tests room and registration binding, refusal before dispatch, expiry, cancellation, framing, effective limit values and uncertain cleanup. The second command runs on a disposable Ubuntu 24.04 x64 build host with the .NET 10 SDK, QEMU system-x86 and utilities, genisoimage, curl, gpgv, the Ubuntu cloud image keyring and configured Ubuntu package indexes. KVM accelerates the guest where available. Setup fetches the signed Ubuntu image and build inputs. The two guest boots have no network interface, outside account or provider call.

Run `gh workflow run rooms-ubuntu.yml --ref main` for both disposable Ubuntu drills. The manual workflow checks out the selected commit, prepares the dependencies on the runner and runs the synthetic fixture and both guest boots offline. The run prints the reviewed SHA, Ubuntu and SDK versions.

The native drill verifies private state and credential canaries, an intentionally inherited host descriptor, distinct simultaneous unit UIDs and scratch files, the actual cgroup limits, descendant exit and cgroup removal on cancellation and timeout. It tests installer reruns and refusal of substituted packages and edited policy. Immediately before reboot the store holds a claimed turn and a live worker tree. The second boot must have a new kernel boot ID, no previous turn cgroup, and exactly one `Unknown` outcome and a paused room. The draft PR records the host versions, exact commits and run links.

## Linux provenance

The following source patterns were read at `9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05`. The resulting runtime has no dependency on that checkout.

| Source | Application to Rooms |
|---|---|
| [lib/common.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/lib/common.sh) | Gate input on containment, exclude inherited authority, and keep workspace and credential trees outside the sandbox. |
| [lib/agents.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/lib/agents.sh) | Give each attempt private scratch space and discard it on exit. |
| [systemd/poe-job@.service](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/systemd/poe-job%40.service) | Use service-manager resource controls and a dedicated identity. Rooms uses one transient unit per turn. |
| [tests/delegated-cgroup.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/tests/delegated-cgroup.sh) | Observe a real descendant in its kernel cgroup and verify cleanup after stopping it. |
| [docs/security.md](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/docs/security.md) | Keep trusted controls outside the worker, mount only required inputs, and verify the boundary with operating-system observations. |
