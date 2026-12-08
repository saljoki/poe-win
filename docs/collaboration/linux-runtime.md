# Ubuntu Rooms runtime

C10 implements the frozen Rooms v1 `ITurnLauncher` for an offline synthetic participant. The supported platform is Ubuntu 24.04 x86-64 with systemd, the unified cgroup hierarchy and bubblewrap. The host must opt in by constructing a launcher for one trusted room and agent registration. The Windows host and scheduled jobs use their existing entry points. [Issue #42](https://github.com/saljoki/poe-win/issues/42) · [Rooms contract](contracts.md) · [Threat model](security.md)

## Host and launcher (C21)

C21 adds a native host for this runtime. [Issue #124](https://github.com/saljoki/poe-win/issues/124). Three pieces run with different privileges:

| Piece | Runs as | Does |
|---|---|---|
| `poe-rooms-host.service` (`/usr/lib/poe-rooms-linux/host`) | `poe-rooms`, a no-login system account | Serves the Rooms API, keeps the Rooms store, schedules turns |
| `poe-rooms-launcher.socket` and `.service` (`worker --launcher`) | root, limited to `CAP_SYS_ADMIN` | Starts one fixed C10 sandbox unit per turn |
| `poe-rooms-turn-*.service` (`/worker` inside bubblewrap) | a fresh dynamic UID per turn | Answers one synthetic turn |

**The host never runs as root.** Before it opens its store or a listener, it checks `/proc/self/status`. It refuses to start if any user ID is root, if it holds any capability, or if `no_new_privs` is not set. It then sends one UDP byte to each of the reserved addresses `192.0.2.1` and `2001:db8::1`. If either send succeeds, traffic could leave the machine, so the host stops. The unit's `IPAddressDeny=any` with `IPAddressAllow=localhost` makes both sends fail with `EPERM`. A machine with no route makes them fail with `ENETUNREACH`. A kernel without IPv6 passes the IPv6 probe, but the IPv4 probe must always run. A `server.pem` that cannot be parsed is a configuration refusal, so the host prints a message and exits with code 3.

**The launcher is the only privileged piece.** systemd owns its socket, `/run/poe-rooms/launcher.sock`, which is owned by root, group `poe-rooms` and mode 0660. For each connection the launcher reads the kernel's `SO_PEERCRED` record. It accepts only the `poe-rooms` UID. It closes every other connection, including root's, without reading further. The launcher takes exactly one frozen v1 `TurnRequest`, bounded and read within five seconds. It runs the request through `LinuxTurnLauncher` with a registration fixed in the launcher, so it never takes a command, path, profile or registration from the caller. At most two turns run at once; a third gets `Denied`/`runtime.busy`. If the host hangs up or sends another byte, the launcher cancels the turn. Cancellation kills and checks the turn's cgroup, as described below. The launcher still sends the settled outcome after a cancellation or its own stop: `Cancelled`, `TimedOut`, or `Unknown` with `runtime.cleanup_unverified`. It gives up on a reply after five seconds. A run that fails or returns a malformed result gets no reply.

Once a request has been sent, the host never abandons it on cancellation. It half-closes the connection, which makes the launcher cancel the turn. It then waits at most 30 seconds for the outcome. That bound exceeds the launcher's worst-case cleanup of about 19 seconds and stays within the host unit's 60-second stop budget. If the outcome is `Unknown`, the host records it as such. If no outcome arrives within the bound, the host records `Unknown`/`runtime.cleanup_unverified`, and the room pauses. The request write is bounded but not cancellable, so a cancelled write cannot hide a dispatch. The launcher keeps uid 0 because systemd allows transient units for uid 0. Its bounding set is `CAP_SYS_ADMIN`, which systemd's `manage-units` check needs without polkit. It also has `no_new_privs`, a read-only system, a private network, `AF_UNIX` only, and a seccomp filter that denies mount, module, reboot, swap, raw I/O, clock and debug calls. The `poe-rooms` account cannot start a system unit itself.

**Authenticated loopback API.** The host listens on `127.0.0.1` only, and the address cannot be configured. A connection hook drops any non-loopback peer before TLS. TLS 1.2/1.3 requires a client certificate whose SHA-256 matches the operator pin. Every request checks that certificate again, so one that expires on an open connection loses access. The shared Rooms endpoint layer also checks the loopback peer, `Host`, `Origin` and the operator header.

**Protected store.** All host state lives in `/var/lib/poe-rooms`: `host.json`, `server.pem` (certificate and private key) and `rooms/` (SQLite). The host checks the following with `lstat`, so it never follows a link:

- The directory and `rooms/` are owned by the host's UID and have mode exactly 0700.
- Each file is a regular file owned by the host, with mode exactly 0600 and one hard link.
- Every ancestor belongs to root or the host and nobody else can write to it. A sticky world-writable ancestor is accepted only when its next component belongs to root or the host.

State files are opened with `O_NOFOLLOW`. The host sets its own file-creation mask to 077, so SQLite's database, WAL, journal and lock files are private without relying on the unit's `UMask`. Nothing is repaired. An unsafe entry stops the host.

**Composition.** The host enrols exactly two participants. One is the Linux fixture (`fixture.linux`, `synthetic-v1`, fixed IDs in `LauncherProtocol`) reached through the launcher. The other is the built-in deterministic `fixture.synthetic` participant. Policy `linux.fixture.v1` permits the authenticated operator only, a non-sensitive Roundtable, those two exact registrations and `StructuredResponse`. Tools are always denied. The scheduler recovers interrupted turns at start and pauses running rooms at stop, like the Windows pilot pump.

**Official login route.** It is disabled. This slice enrols no provider, executable, account or login profile, and the launcher cannot run anything but the fixture. A provider login on Linux remains blocked until its terms, entitlement and containment are verified and the owner approves it. The live gate is separate and stays off.

### Install, rerun and roll back

```sh
dotnet publish src/Poe.Runtime.Linux -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o out/linux-worker
dotnet publish src/Poe.Host.Linux -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o out/linux-host
sudo bash install/linux/install.sh /root/rooms-release/Poe.Runtime.Linux [sha256]
sudo bash install/linux/install-host.sh /root/rooms-release/Poe.Host.Linux [sha256]
```

`install.sh` installs the worker, the AppArmor profile, the `poe-rooms` account (through `/usr/lib/sysusers.d/poe-rooms.conf`) and the launcher socket and service. It enables and starts the socket. `install-host.sh` requires those. It installs the host and `poe-rooms-host.service`, creates `/var/lib/poe-rooms` (0700, `poe-rooms`) and enables the unit. The unit starts only once `host.json` exists (`ConditionPathExists`).

Both installers apply the same trust rules to the payload: a canonical path that only root can write to, or an independently supplied SHA-256. Every managed file must be absent or byte-identical to the installer's copy. Otherwise the installer refuses before changing anything: an edited unit, sysusers file or AppArmor profile, or an existing `poe-rooms` account that the installer did not create. `install-host.sh` runs the staged payload's `--self-check` as `poe-rooms` with an empty environment, so a payload that cannot start is never installed. Rerunning with the installed release changes nothing. Installing a different release keeps the replaced binary and unit in `/usr/lib/poe-rooms-linux/.rollback`. `sudo bash install/linux/install-host.sh --rollback` restores them after its own self-check and restarts a running host. If the installed unit fails `systemd-analyze verify` or the self-check, the installer restores the previous release automatically.

Configure the host by writing `host.json` and `server.pem` into `/var/lib/poe-rooms` as `poe-rooms` with mode 0600, then run `systemctl start poe-rooms-host`:

```json
{"ConfigVersion":1,"Enabled":true,"Port":8743,"ServerCertificateSha256":"<64 lower-case hex>","OperatorCertificateSha256":"<64 lower-case hex>"}
```

The server certificate needs the IP SAN `127.0.0.1`, server-auth usage and its private key. The operator certificate needs client-auth usage. The two pins must differ. Unknown fields, duplicate fields and missing values are refused. To upgrade the runtime, stop admitting turns first: `install.sh` restarts a running launcher, which cancels its turns.

## Turn boundary

The coordinator supplies an enrolled `fixture.linux` registration with model `synthetic-v1` and binds it to the room. Each request must match that binding, the permitted entitlement, Roundtable mode and the enrolled capabilities. The only supported optional capability is a structured response. The fixed worker returns an assessment, peer reply or synthesis according to the turn purpose. Live provider executables and login profiles remain outside this enrollment.

Each invocation asks the system service manager to create a uniquely named transient unit with its own unprivileged dynamic user, no new privileges, an empty capability bounding set, a private network and control-group-wide process termination. The coordinator uses fixed executable paths and argument lists. Request bytes travel over pipes. The manager launches bubblewrap with an explicit user, PID, network, UTS, IPC and cgroup namespace. The private UTS namespace uses the fixed hostname `poe-room`. Nested user namespaces are disabled. The worker sees one executable, individual read-only Ubuntu runtime libraries, a read-only private proc filesystem, synthetic devices and a 16 MiB scratch tmpfs. Its temporary account, filesystem and command environment carry no provider, operator or publisher credentials.

Before accepting a request, the worker checks its UID, capabilities, network and filesystem view. After the worker signals readiness, the coordinator reads the actual turn cgroup controls. It requires at most 32 tasks, 256 MiB memory and zero swap. Missing controls refuse the turn. The coordinator sends a four-byte little-endian length followed by a frozen v1 envelope. It bounds both directions before allocation, rejects trailing output and waits for the worker's exit. The caller's cancellation and the earlier of its deadline or the 12-minute pilot limit bound the exchange. The unit also has an independent lifetime limit. Before dispatch, the coordinator opens the kernel kill handle for this specific turn cgroup. Cancellation kills the group and stops the unit. The coordinator checks that the kernel has removed the cgroup before it reports completion. If a successful worker’s cgroup is still present after five seconds of collection checks, the launcher drops the answer and returns `Unknown` with `runtime.cleanup_unverified` so the host can pause the room.

The privileged coordinator must authenticate its caller, select registrations server-side, apply room classification and credential screening, and acquire the durable turn claim before dispatch. C02 owns pause-on-recovery and exactly-once settlement. The worker has no listener. Its boot-time services are the launcher socket and the C21 host unit described above. WSL, Windows interoperability and host drive mounts are outside this runtime's supported environment.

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
dotnet run --project tests/Poe.Host.Linux.Tests -c Release
bash tests/Poe.Runtime.Linux.Tests/ubuntu-vm.sh
```

The portable runtime suite tests:

- room and registration binding, and refusal before dispatch;
- expiry and cancellation;
- framing, effective limit values and uncertain cleanup.

The portable host suite runs on Linux x86-64 and prints an explicit skip elsewhere. It tests:

- configuration parsing;
- loopback peers;
- the host identity and egress checks;
- every store rule, both against injected `lstat` results and against the real filesystem, with links, hard links and modes;
- certificate pins;
- policy and the host account lookup;
- the launcher over a real Unix socket, with real `SO_PEERCRED`: refused peers, malformed and truncated frames, a silent connection, hang-up, an extra byte, stop and the busy limit;
- the host's launcher client;
- an offline room through the composed host, with real Kestrel mTLS, SQLite and the launcher protocol, followed by a restart.

The ubuntu-vm.sh command runs on a disposable Ubuntu 24.04 x64 build host with:

- the .NET 10 SDK, QEMU system-x86 and its utilities;
- genisoimage, curl and gpgv;
- the Ubuntu cloud image keyring;
- configured Ubuntu package indexes.

KVM accelerates the guest where available. Setup fetches the signed Ubuntu image and build inputs. The two guest boots have no network interface, outside account or provider call.

Run `gh workflow run rooms-ubuntu.yml --ref <branch>` for both disposable Ubuntu drills. The manual workflow:

- checks out the selected commit;
- prepares the dependencies on the runner;
- runs the synthetic fixture and both guest boots offline;
- prints the reviewed SHA, Ubuntu and SDK versions.

The **native drill** checks:

- private state and credential canaries;
- an intentionally inherited host descriptor;
- distinct simultaneous unit UIDs and scratch files;
- the actual cgroup limits;
- descendant exit and cgroup removal on cancellation and timeout.

It then checks the installed launcher:

- The socket owner and mode are as described above.
- Root and outside accounts get no turn.
- The host account gets a real sandboxed turn.
- A turn for another agent is denied.
- The launcher's `CapBnd`, `CapEff`, `no_new_privs` and seccomp state are as described above.
- `poe-rooms` cannot start a unit.
- The host unit's IP filter refuses a non-loopback send that succeeds without it, and still allows loopback.

The **two-boot drill** runs in the disposable guest.

- **Worker installer checks.** It tests installer reruns and refusal of substituted packages and edited policy.
- **Host installer checks.** It installs host release A and confirms that a rerun is a no-op. It confirms refusal of a wrong digest, of a payload that cannot start and of an edited unit. It then upgrades to release B, rolls back to A and confirms that a second rollback is refused.
- **First boot.** The installed host runs as `poe-rooms` with no capabilities, `no_new_privs`, only `127.0.0.1:8743` and the IP filter. It refuses clients without the pinned certificate. It completes an offline room through the real launcher and sandboxed worker. Immediately before reboot the C10 store holds a claimed turn and a live worker tree.
- **Second boot.** It must have a new kernel boot ID, no previous turn cgroup, exactly one `Unknown` outcome and a paused room. The enabled host must restart on its own, show the first-boot room unchanged and complete a new room.

The draft PR records the host versions, exact commits and run links.

## Linux provenance

The following source patterns were read at `9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05`. The resulting runtime has no dependency on that checkout.

| Source | Application to Rooms |
|---|---|
| [lib/common.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/lib/common.sh) | Gate input on containment, exclude inherited authority, and keep workspace and credential trees outside the sandbox. |
| [lib/agents.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/lib/agents.sh) | Give each attempt private scratch space and discard it on exit. |
| [systemd/poe-job@.service](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/systemd/poe-job%40.service) | Use service-manager resource controls and a dedicated identity. Rooms uses one transient unit per turn. |
| [tests/delegated-cgroup.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/tests/delegated-cgroup.sh) | Observe a real descendant in its kernel cgroup and verify cleanup after stopping it. |
| [docs/security.md](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/docs/security.md) | Keep trusted controls outside the worker, mount only required inputs, and verify the boundary with operating-system observations. |
