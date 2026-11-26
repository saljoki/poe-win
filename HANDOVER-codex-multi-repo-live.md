# Handover: multi-repo targets and the live lane (Codex)

- **Repo:** `saljoki/poe-win`
- **Spec:** `docs/specs/multi-repo-and-live-lane.md`
- **Base branch:** `windows/spec-multi-repo-live`, which carries the spec and is stacked on PRs #5–#13. Rebase onto `main` if those have merged by the time you start.
- **Your branches:**
  - `windows/multi-repo` (Part A), PR into `windows/spec-multi-repo-live`;
  - then `windows/live-lane` (Part B), PR into `windows/multi-repo`.

## Prompt

You are implementing Part A, then Part B, of `docs/specs/multi-repo-and-live-lane.md` in `saljoki/poe-win` (Poe for Windows, C# .NET 10 plus PowerShell 5.1 installers).

1. Read `AGENTS.md`, `docs/spec.md` and the spec above first. The spec wins over the code, and the PR description lists every ambiguity you resolved.
2. Follow the existing patterns:
   - **Queue changes:** queue transitions live in `QueueStore`, with invariants in `Valid()`.
   - **Code layout:** keep the per-target logic in `Pipeline`, add a thin coordinator over it, and keep native process control in `WindowsJob`.
   - **Credentials:** credentials are machine-DPAPI files in the SYSTEM-only `state` directory.
   - **Alerts:** alerts go through `Notifier`, and never contain agent text.
3. **Security rules:**
   - Validate every externally sourced name or path with an anchored regex.
   - Never put credentials on a command line.
   - The live account gets no Poe token and no access to `state`.
   - Treat `live-status.json` as untrusted input.
4. **Tests:** `export PATH=<dotnet10>:$PATH; dotnet run --project tests/PoeWin.Tests -c Release` must pass with zero failures. Add the portable tests the spec lists. The PowerShell scripts must parse; the repo has no linter, so parse each with the PowerShell parser. Never call real GitHub, Claude or Codex from tests: use the fakes in `tests/PoeWin.Tests` (`RepoService`, `LifecycleService`, `TelegramSink`, `FakeNet`).
5. **PRs:** open each PR as a draft. Its description must cover what changed, the checks that actually ran, what you could not run (anything Windows-native), and the ambiguities you resolved. Do not merge.
6. Stop after Part A's PR is open and its tests are green. Start Part B only after Claude's review comments on Part A are addressed.

If Ata hasn't answered the spec's open questions when you reach Part B, build the defaults listed there and flag them in the PR.
