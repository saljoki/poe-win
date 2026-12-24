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

Once a request has been sent, the host never abandons it on cancellation. It half-closes the connection, which makes the launcher cancel the turn. It then waits at most 30 seconds for the outcome. That bound exceeds the launcher's worst-case cleanup of about 19 seconds and stays within the host's 45-second stop budget. If the outcome is `Unknown`, the host records it as such. If no outcome arrives within the bound, the host records `Unknown`/`runtime.cleanup_unverified`, and the room pauses. The request write is bounded but not cancellable, so a cancelled write cannot hide a dispatch. The launcher keeps uid 0 because systemd allows transient units for uid 0. Its bounding set is `CAP_SYS_ADMIN`, which systemd's `manage-units` check needs without polkit. It also has `no_new_privs`, a read-only system, a private network, `AF_UNIX` only, and a seccomp filter that denies mount, module, reboot, swap, raw I/O, clock and debug calls. The `poe-rooms` account cannot start a system unit itself.

**Authenticated loopback API.** The host listens on `127.0.0.1` only, and the address cannot be configured. A connection hook drops any non-loopback peer before TLS. TLS 1.2/1.3 requires a client certificate whose SHA-256 matches the operator pin. Every request checks that certificate again, so one that expires on an open connection loses access. The shared Rooms endpoint layer also checks the loopback peer, `Host`, `Origin` and the operator header.

**Protected store.** All host state lives in `/var/lib/poe-rooms`: `host.json`, `server.pem` (certificate and private key) and `rooms/` (SQLite). The host checks the following with `lstat`, so it never follows a link:

- The directory and `rooms/` are owned by the host's UID and have mode exactly 0700.
- Each file is a regular file owned by the host, with mode exactly 0600 and one hard link.
- Every ancestor belongs to root or the host and nobody else can write to it. A sticky world-writable ancestor is accepted only when its next component belongs to root or the host.

State files are opened with `O_NOFOLLOW`. The host sets its own file-creation mask to 077, so SQLite's database, WAL, journal and lock files are private without relying on the unit's `UMask`. Nothing is repaired. An unsafe entry stops the host.

**Composition.** The host enrols exactly two participants. One is the Linux fixture (`fixture.linux`, `synthetic-v1`, fixed IDs in `LauncherProtocol`) reached through the launcher. The other is the built-in deterministic `fixture.synthetic` participant. Policy `linux.fixture.v1` permits the authenticated operator only, a non-sensitive Roundtable, those two exact registrations and `StructuredResponse`. Tools are always denied. The scheduler recovers interrupted turns at start and pauses running rooms at stop, like the Windows pilot pump.

**Stopping.** The host follows [Amendment 4](../specs/rooms-contract-v1-amendments.md#11-amendment-4), as the Windows pilot host does, with its own time limits. On SIGTERM, also one that arrives while it is still starting, it stops dispatching at once and cancels the turn in flight. It then drops any connection that is still open after five seconds and lets the turn settle. It writes the outcome of a turn that the store has refused so far, also if the operator has paused or cancelled the room, and pauses a room that is still running. It has 45 seconds, and it retries until that time is up while the store is busy. It exits with code 0 only if, within that time, the scheduler finished, every pause was written and no turn was left without an outcome.

Otherwise the stop was not clean, and the host exits with code 1. If the time runs out, it logs that at the deadline, even while the database is locked. It starts no new pause after the deadline. A write already in progress is allowed to end, but a pause that lands late does not make the stop clean. If a turn is still settling, or a busy store still refuses its outcome or the pause that follows, the host first keeps the store open until both are written, for at most 780 seconds (the longest turn plus a minute). Today's launcher client settles a cancelled turn within 35 seconds, so that wait is long only if the store stays busy. A turn that still has no outcome after it is left to startup recovery.

A start that fails by itself is not such a stop, even if SIGTERM came during it, for example when the database stays busy for more than five seconds. The host then names the reason, exits with code 3 and pauses nothing.

The host does not retry a refusal that another attempt cannot change. Examples are a store that fails outright instead of being busy, and a claimed turn that this host is not running. The stop is then unclean at once, and the log names the reason. Startup recovery settles such a turn. The Windows pilot host differs in one point: it also retries a store that fails outright.

The unit's `TimeoutStopSec=15min` covers both limits, so systemd does not kill a host that is still settling a turn. After an unclean stop systemd shows the unit as `failed`, for example in `systemctl status poe-rooms-host`. It does not restart a host that was stopped with `systemctl stop`. If the host stopped for another reason, `Restart=on-failure` starts it again. A room that could not be paused stays Running, and its downtime counts against its budget.

**Official login route.** It is disabled. This host enrols no provider, executable, account or login profile, and the launcher cannot run anything but the fixture. The supported design for a provider login on Linux, and the offline gate that refuses it today, are described in [Supported provider login](#supported-provider-login-design-route-disabled) below. The live gate is separate and stays off.

### Install, rerun and roll back

```sh
dotnet publish src/Poe.Runtime.Linux -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o out/linux-worker
dotnet publish src/Poe.Host.Linux -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o out/linux-host
sudo bash install/linux/install.sh /root/rooms-release/Poe.Runtime.Linux [sha256]
sudo bash install/linux/install-host.sh /root/rooms-release/Poe.Host.Linux [sha256]
```

`install.sh` installs the worker, the AppArmor profile, the `poe-rooms` account (through `/usr/lib/sysusers.d/poe-rooms.conf`) and the launcher socket and service. It enables and starts the socket. `install-host.sh` requires those. It installs the host and `poe-rooms-host.service`, creates `/var/lib/poe-rooms` (0700, `poe-rooms`) and enables the unit. The unit starts only once `host.json` exists (`ConditionPathExists`).

`install.sh` checks AppArmor's parser, any existing profile and the payload digest before it creates its installation directory. It refuses a payload larger than 512 MiB before staging it, then verifies a root-only staged copy of the payload and installs that copy. Every refusal before that point leaves nothing behind. A later failure leaves at most the installer-owned directory and the files already renamed into place, and a rerun of the same release accepts them. Later failures are a policy the kernel will not load (`AppArmor policy did not load`), the account checks and the launcher socket failing to start. Both installers apply the same trust rules to the payload: a canonical path that only root can write to, or an independently supplied SHA-256. Every managed file must be absent or byte-identical to the installer's copy. Otherwise the installer refuses before changing anything: an edited unit, sysusers file or AppArmor profile, or an existing `poe-rooms` account that the installer did not create. `install-host.sh` runs the staged payload's `--self-check` as `poe-rooms` with an empty environment, so a payload that cannot start is never installed. Rerunning with the installed release changes nothing. Installing a different release keeps the replaced binary and unit in `/usr/lib/poe-rooms-linux/.rollback`. `sudo bash install/linux/install-host.sh --rollback` restores them after its own self-check and restarts a running host. If the installed unit fails `systemd-analyze verify` or the self-check, the installer restores the previous release automatically.

Hosts installed before the 15-minute stop limit have a unit with `TimeoutStopSec=60s`. `install-host.sh` recognises that exact file as its own and replaces it. It keeps the replaced release with its old unit for `--rollback`, as in any other upgrade.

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
- the seat-login gate. Each refusal is checked from a machine that passes every check, and the shipped references refuse all four providers;
- the launcher over a real Unix socket, with real `SO_PEERCRED`: refused peers, malformed and truncated frames, a silent connection, hang-up, an extra byte, stop and the busy limit;
- the host's launcher client;
- stopping: a real SIGTERM, a stop during startup or while a request is still arriving, a store that is busy briefly, until just after the stop budget or for longer, a turn that is still settling at the deadline, a turn whose outcome the store refused before or during the stop, a claimed turn that nobody runs, and the exit code each time;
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

It then stops a held turn **end to end through the installed launcher**. The host side is the host's real `LauncherClient`, run as `poe-rooms` in its own process. The launcher is the installed socket-activated unit, and the worker is the installed fixture. Neither is changed for the drill. A runtime drop-in, `/run/systemd/system/poe-rooms-turn-.service.d`, limits new turn units to 5% CPU. The drill waits until the launcher holds the turn cgroup's `cgroup.kill` handle, which it opens only after the worker is ready and the limits are verified. It then freezes the cgroup, so the fixture cannot answer first. Three stops follow:

- The host client cancels. It gets the launcher's `Cancelled`.
- The turn deadline passes. The host client gets `TimedOut`.
- `systemctl stop poe-rooms-launcher.service` runs while the turn is held. The host client gets `Cancelled`.

After each stop, every observed process identity is gone and the cgroup is removed. The socket stays active, and the next host turn succeeds through a newly activated launcher.

The native job also runs the installer guard harness from the checkout (below).

The **two-boot drill** runs in the disposable guest.

- **Worker installer checks.** It tests installer reruns and refusal of substituted packages and edited policy.
- **Host installer checks.** It installs host release A and confirms that a rerun is a no-op. It confirms refusal of a wrong digest, of a payload that cannot start and of an edited unit. It then upgrades to release B, rolls back to A and confirms that a second rollback is refused.
- **First boot.** The installed host runs as `poe-rooms` with no capabilities, `no_new_privs`, only `127.0.0.1:8743` and the IP filter. It refuses clients without the pinned certificate. The operator pauses a room over the authenticated API while its Linux turn is held as above. The host's engine cancels the turn, `LauncherClient` half-closes and the launcher kills the turn cgroup. The room records that turn as `Cancelled`, never `Unknown`, and stays paused, and the turn's processes and cgroup are gone. The host then completes an offline room through the real launcher and sandboxed worker. Immediately before reboot the C10 store holds a claimed turn and a live worker tree.
- **Second boot.** It must have a new kernel boot ID, no previous turn cgroup, exactly one `Unknown` outcome and a paused room. The enabled host must restart on its own, show the first-boot room unchanged and complete a new room.

The **installer guard harness**, `tests/Poe.Runtime.Linux.Tests/installer-checks.sh`, runs as root on a disposable Ubuntu 24.04 machine or container: `sudo bash tests/Poe.Runtime.Linux.Tests/installer-checks.sh [installer-directory]`. Each scenario runs in its own private mount namespace, and a scenario refuses to start outside it. `/usr`, `/etc`, `/var`, `/run` and `/opt` are overlays whose upper layers are discarded. `/tmp` and the scratch area are private tmpfs mounts. So the machine is never changed, even when a scenario is killed. `systemctl`, `systemd-analyze`, `apparmor_parser` and `bwrap` are logging stubs. `systemd-sysusers`, `setpriv`, `getent` and `install` are the real tools. The harness has 18 scenarios. It covers:

- every `install.sh` and `install-host.sh` refusal, each checked for its exact message, for leaving the managed files, `/etc/passwd`, `/etc/group`, `/etc/shadow` and `/etc/gshadow` byte-identical, and for leaving no staging file. Later failures are checked for staging files too;
- installation modes, rerun, upgrade, `--rollback` and automatic rollback;
- the staged copy: the digest is checked on the staged bytes and those bytes are installed, even if the payload changes afterwards. The staging directory is root-only and an oversized payload is refused before staging;
- the self-check identity. The payload itself verifies that it runs as `poe-rooms` with no supplementary groups, `no_new_privs`, every capability set empty and the three fixed variables. The installer runs with a non-empty inheritable set and an extra variable, so a self-check that does not clear them fails.

Real-systemd behaviour stays covered by the two-boot drill.

The draft PR records the host versions, exact commits and run links.

## Supported provider login (design, route disabled)

The official login route stays **disabled**. This section explains how each provider's own interactive login could serve a dedicated Linux seat. It covers where the login would live, which process could read it and how it is revoked. It also lists the proof needed before anything is enabled. Only the offline parts are implemented: the seat catalogue, the owner's record, the layout checks and a gate that refuses (`src/Poe.Host.Linux/SeatLogin.cs`). Nothing here runs a provider client, reads a login or contacts a provider. Sources were checked on 2026-12-08.

### Principles

- **One seat account per provider.** The seats are `poe-seat-claude`, `poe-seat-codex`, `poe-seat-agy` and `poe-seat-grok`. Each is a system account with the shell `/usr/sbin/nologin` and the home `/var/lib/poe-rooms-seats/<id>`. That home is owned by the seat and has mode 0700. `/var/lib/poe-rooms-seats` and its ancestors are root-owned, and nobody else can write to them.
- **Separation from the host and the launcher socket.** A seat is never `poe-rooms`, never root and never in systemd's dynamic UID range. It is not in the `poe-rooms` group, whose members can open the launcher socket. The host's state stays in `/var/lib/poe-rooms`, and the host account cannot enter a seat home.
- **The login stays where the provider's client wrote it.** The owner signs in once, interactively, as the seat account, with the provider's own client and a clean environment. Poe never asks for, copies, moves, prints, logs or forwards a token, and it never reads a seat's login file. Only the seat's own processes and root can read the login.
- **Interfaces that would copy a token are excluded.** These are `claude setup-token`, which prints a long-lived token for an environment variable, `codex login --with-api-key` and `--with-access-token`, `XAI_API_KEY`, `GEMINI_API_KEY` and `AGY_ADC_AUTH`. API keys belong to a separately approved paid route, never to a seat.
- **Pinned client.** The official client is a reviewed binary at `/usr/local/lib/poe-rooms-seats/<id>/<name>`. It is root-owned, nobody else can write to it, and its SHA-256 is pinned in `SeatApprovals.ClientPins`, which only a reviewed commit can change. A seat never auto-updates a client it runs.

### Per provider

| | Claude Code | Codex CLI | Antigravity CLI | Grok Build |
|---|---|---|---|---|
| **Official login** | `claude auth login`. If no browser opens, the owner copies the URL and pastes the returned code into the terminal ([Authentication](https://code.claude.com/docs/en/iam#log-in-to-claude-code)) | `codex login --device-auth` ([`LoginCommand`, cli/src/main.rs L527-L573 at rust-v0.174.0](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/cli/src/main.rs#L527-L573)). Without that flag, the browser flow listens on `127.0.0.1:1455` ([login/src/server.rs L79, L197](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/login/src/server.rs#L79-L197)) | An interactive `agy` session, choosing Google OAuth. Over SSH, the owner copies the printed URL and pastes back the code ([Install and authenticate](https://antigravity.google/docs/install/)) | `grok login --device-auth`, "for headless or remote environments" ([CLI reference](https://docs.grok.com/build/cli/reference)) |
| **Where the login lives on Linux** | `~/.claude/.credentials.json`, mode 0600 ([Credential management](https://code.claude.com/docs/en/iam#credential-management)) | `$CODEX_HOME/auth.json` (default `~/.codex`), or the OS keyring under `cli_auth_credentials_store` `keyring` or `auto` ([Codex authentication](https://learn.chatgpt.com/docs/auth); [storage.rs L166-L168](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/login/src/auth/storage.rs#L166-L168)). The file is written as a private 0600 temporary file and renamed into place ([L282-L292](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/login/src/auth/storage.rs#L282-L292)). The seat passes `-c cli_auth_credentials_store="file"` | The OS keyring: the Linux Secret Service over D-Bus. No file path is documented ([Install and authenticate](https://antigravity.google/docs/install/); [Troubleshooting](https://antigravity.google/docs/cli/troubleshooting/)) | `~/.grok/auth.json`, written owner-only (0600) ([Authentication guide](https://github.com/xai-org/grok-build/blob/master/crates/codegen/xai-grok-pager/docs/user-guide/02-authentication.md)) |
| **Seat file checked** | `/var/lib/poe-rooms-seats/claude-code/.claude/.credentials.json` | `/var/lib/poe-rooms-seats/codex-cli/.codex/auth.json` | none: no file store | `/var/lib/poe-rooms-seats/grok-build/.grok/auth.json` |
| **Variables that would bypass the login** | `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `CLAUDE_CODE_OAUTH_TOKEN`, `apiKeyHelper` and cloud-provider switches all rank above the subscription login ([Authentication precedence](https://code.claude.com/docs/en/iam#authentication-precedence)) | `CODEX_API_KEY` and `OPENAI_API_KEY` (see [providers.md](providers.md)) | `GEMINI_API_KEY` with `modelProvider`, and `AGY_ADC_AUTH` | `XAI_API_KEY`. A stored session takes precedence over it |
| **Revocation** | `/logout` at the seat's prompt, then removal of the owner's record. The page documents that logout "removes and revokes" only for the keyless Console sign-in. **Server-side revocation of a claude.ai login is not documented** | `codex logout`. It calls `https://auth.openai.com/oauth/revoke`, then deletes every store ([manager.rs L242](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/login/src/auth/manager.rs#L242), [L1094-L1113](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/login/src/auth/manager.rs#L1094-L1113)) | `/logout`. It clears active credentials and local caches and purges saved keyring profiles | `grok logout`. It clears cached credentials. **Server-side revocation is not documented** |
| **Linux seat status** | Feasible as a file store. Provider permission is unverified ([legal and compliance](https://code.claude.com/docs/en/legal-and-compliance); see [providers.md](providers.md)) | Feasible as a file store. No consumer-plan entitlement is recorded ([providers.md](providers.md)) | **Blocked.** A seat account has no desktop session. The Secret Service must be running and unlocked, and the CLI otherwise fails with "secret keyring is locked". An unattended unlock would need the keyring password stored on the machine, which is a copied secret | Feasible as a file store. The owner's decision in #114 covers Windows seats; a Linux seat needs its own decision line in `SeatApprovals` |

**Provider notes** (checked 2026-12-10):

- **Claude Code.**
  - `CLAUDE_CONFIG_DIR` moves `.credentials.json` out of `~/.claude`. Anthropic profiles in `~/.config/anthropic`, `ANTHROPIC_PROFILE` and the federation variables add credentials that can rank above or beside the subscription login ([Authentication](https://code.claude.com/docs/en/iam#authentication-precedence)). The seat environment carries none of these variables. The live proof must show that the seat home has no `.config/anthropic`.
  - A claude.ai login has an end date, which `claude auth status --text` shows as `Sign-in ends`, and using Claude Code does not extend it ([Check when a stored login ends](https://code.claude.com/docs/en/iam#check-when-a-stored-login-ends)). An unattended seat therefore stops working at that date until the owner signs in again. The pilot must record the date.
- **Codex CLI.**
  - `--device-auth` works only where device-code sign-in is allowed for the ChatGPT account or workspace. Otherwise the owner uses the browser flow, with `127.0.0.1:1455` forwarded over SSH.
  - The source code is the only evidence for this flag, for the 1455 callback and for logout revoking tokens. The public authentication page documents only "Log out" in the apps and the `auth.json` file. The live pilot must confirm all three against the pinned version.
- **Grok Build.** The CLI reference documents only `grok login --device-auth` and `grok logout`. The `~/.grok/auth.json` path, its 0600 mode and the rule that a stored session takes precedence over `XAI_API_KEY` come from the authentication guide in the `xai-org/grok-build` repository, not from docs.grok.com. The seat environment still drops `XAI_API_KEY`.

For every seat, these are emergency revocations: delete the owner's record (the gate then refuses), stop the seat's units, and remove the seat home (`userdel -r poe-seat-<p>`). Any session the provider still holds is then revoked in the provider's account settings, where the provider offers that.

### Which process can read a login

| Process | Can it read a seat login? |
|---|---|
| The official client, running as the seat account | Yes, and only it. This includes the interactive login now and, later, a seat turn started by the launcher. |
| `poe-rooms-host` (`poe-rooms`) | No. The seat home is 0700 and belongs to another UID. |
| The fixture worker (a dynamic UID in bubblewrap) | No. Its view contains one executable and selected libraries, and no host directory is mounted. |
| The root launcher | It is root, so the kernel would allow it. Its code never opens a seat path. A future seat unit would run as the seat account, not as the launcher. Adding `InaccessiblePaths=-/var/lib/poe-rooms-seats` to the launcher unit is a follow-up. It changes the managed unit, which `install.sh` refuses to replace on an existing machine, so it needs an upgrade path first. |
| Any process the model asks the client to run | It would share the seat UID, so it could read the login. This is why seats keep every tool disabled (see [providers.md](providers.md)). Proving that no tool process exists is part of the proof below. |
| Root and the owner | Yes. Out of scope: root is trusted. |

### The offline gate (`host --seat-login <provider>`)

The owner runs `sudo /usr/lib/poe-rooms-linux/host --seat-login <claude-code|codex-cli|antigravity-cli|grok-build>`. It reads only metadata, the owner's record and the client's bytes, and it never runs the client. It refuses, with exit code 3, unless all of the following hold:

1. **Owner decision.** `SeatApprovals.OwnerDecisions` holds the owner's decision link for this provider. A reviewed commit adds it. Today none is recorded.
2. **Reviewed client pin.** `SeatApprovals.ClientPins` holds the reviewed SHA-256. Today none is recorded.
3. **File credential store.** The provider keeps its login in a file. Antigravity's Secret Service store is refused.
4. **Owner's record.** `/etc/poe-rooms/seat-login/<id>.json` is a root-owned regular file with one link, and nobody else can write to it or its ancestors. It holds nonsecret evidence only:

   ```json
   {"SchemaVersion":1,"Provider":"claude-code","OwnerDecision":"<decision link>","DecidedUtc":"2026-12-08T00:00:00+00:00","ClientSha256":"<64 lower-case hex>"}
   ```

   It is at most 4 KiB. Unknown, duplicate or missing members are refused, and the time must be UTC and not in the future. It must repeat the host-owned decision and pin exactly. A record cannot supply either one.
5. **Client.** The client is a root-owned regular file, executable, with no setuid, setgid or sticky bit and one link. Nobody else can write to it or its ancestors. Its SHA-256 equals the pin.
6. **Seat account.** There is exactly one passwd entry, as described in the principles above. No other account, including another seat, may share its numeric UID, because the home and login file are protected by UID. UIDs are compared as numbers, as the C library reads them (`0990` is 990), and a passwd entry whose UID cannot be read refuses the seat.
7. **Layout.** The seat root, home, profile directories and any existing login file are checked as described in the principles above. The login file must be the seat's own regular file, mode 0600, with one link. A seat that is not yet signed in passes.
8. **Route switch.** `SeatApprovals.LoginRouteEnabled` is `false`, so even a machine that passes every check is refused with "The official login route is disabled in this build."

When the route is enabled in the future, the owner signs in at the console or over SSH with the provider's own command, for example:

```sh
sudo runuser -u poe-seat-codex -- env -i HOME=/var/lib/poe-rooms-seats/codex-cli PATH=/usr/bin:/bin TERM="$TERM" \
  /usr/local/lib/poe-rooms-seats/codex-cli/codex -c 'cli_auth_credentials_store="file"' login --device-auth
```

The owner then runs `--seat-login` again, so the new login file's owner and mode are checked.

### Proof needed before enabling a seat

Each item is evidence for one provider, recorded in the PR that enables it:

1. **Owner decision** on the provider's terms and entitlement for this unattended Linux use. The link and time go into `SeatApprovals.OwnerDecisions` through a reviewed commit.
2. **Reviewed client.** The version, the SHA-256 and the review link go into `SeatApprovals.ClientPins`.
3. **C27 seat runtime review.**
   - The launcher would start a transient unit as the seat account, with `ProtectSystem=strict`, `ProtectHome=tmpfs` plus `BindPaths=` for the seat home only, `NoNewPrivileges=yes` and an empty capability set.
   - The environment would be an allow-list, so none of the bypass variables above reach the client.
   - The tool vector from [providers.md](providers.md) would apply, and cgroup kill and cleanup would work as for the fixture.
4. **C28 egress policy** for the seat unit. A seat needs to reach its provider, which the host unit's loopback-only filter must keep denying for the host itself.
5. **Disposable live pilot** on Ubuntu 24.04, with a non-sensitive room only, showing all of the following:
   - After the interactive login, the file is the seat's own, mode 0600.
   - `poe-rooms` gets `EACCES` reading it.
   - The fixture worker's canary check cannot see `/var/lib/poe-rooms-seats`.
   - `--seat-login` passes the layout checks.
   - A seat turn runs no tool process.
   - The provider's logout removes the file, after which the gate still passes the layout and the client reports that it is signed out.
   - The billing checks for the provider (see [providers.md](providers.md), [google.md](google.md) and [grok.md](grok.md)) show no paid route.
6. **Antigravity only:** a supported way for a seat account to use the Secret Service without storing its unlock secret. Until one exists, this seat stays blocked.

## Linux provenance

The following source patterns were read at `9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05`. The resulting runtime has no dependency on that checkout.

| Source | Application to Rooms |
|---|---|
| [lib/common.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/lib/common.sh) | Gate input on containment, exclude inherited authority, and keep workspace and credential trees outside the sandbox. |
| [lib/agents.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/lib/agents.sh) | Give each attempt private scratch space and discard it on exit. |
| [systemd/poe-job@.service](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/systemd/poe-job%40.service) | Use service-manager resource controls and a dedicated identity. Rooms uses one transient unit per turn. |
| [tests/delegated-cgroup.sh](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/tests/delegated-cgroup.sh) | Observe a real descendant in its kernel cgroup and verify cleanup after stopping it. |
| [docs/security.md](https://github.com/saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/docs/security.md) | Keep trusted controls outside the worker, mount only required inputs, and verify the boundary with operating-system observations. |
