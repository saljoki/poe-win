# GitHub agent identity (C33): offline, off by default

[Issue #151](https://github.com/saljoki/poe-win/issues/151). `Poe.GitHub.Identity` lets each AI agent comment, open draft pull requests and review as its own GitHub App, while the owner keeps the repository and the merge.

It is a library and an MCP front end for agents, with offline tests. No host uses them, no app has been created and no real key or token has been used. Turning it on needs the host work, the owner setup and the live pilot described below. GitHub's documentation was checked on 2026-12-23; the links are beside each claim.

## How it works

One agent is tied to one private GitHub App, one installation and one repository. The broker signs in as that app, does one fixed operation at a time, and records it. An agent never receives a key or a token. Each call is made under an assignment the owner approved, and the assignment supplies the repository, issue, branch and pull request.

| Operation | Role | Token permissions it asks for |
| --- | --- | --- |
| Claim the assigned issue (the broker writes the text) | Builder | Issues write |
| Comment on the assigned issue | Builder | Issues write |
| Comment on the assigned pull request | Either | Pull requests write |
| Open one draft pull request from the assigned branch, at an exact commit | Builder | Contents read, Pull requests write |
| Submit one review per commit: approve, request changes or comment | Reviewer | Pull requests write |
| Read a pull request or its reviews; record them for the report | Either | Pull requests read |
| Read a pull request's checks | Either | Checks, Commit statuses and Pull requests read |

Every token also has Metadata read. Each token is for one repository and only the permissions in its row; the broker checks what GitHub returns and refuses anything different. GitHub's tokens last one hour and can be [narrowed by repository and permission](https://docs.github.com/en/rest/apps/apps?apiVersion=2022-11-28#create-an-installation-access-token-for-an-app). The broker keeps them in memory, renews them five minutes early, and drops them on revocation or a 401.

`BotCommitIdentity.For` gives the author name and email for a commit an agent wrote. Commit metadata is whatever the committer typed: it proves nothing. Only the account that made the pull request, comment or review is authenticated.

## What it cannot do

There is no code here to merge, push, move or create a branch, change files, settings, protection or workflows, start a deployment, call any other GitHub address, or hand out a credential. `RefuseProhibited` records that an agent asked for one of these.

This does not rest on the broker alone. GitHub needs [Contents write](https://docs.github.com/en/rest/authentication/permissions-required-for-github-apps?apiVersion=2022-11-28) to merge a pull request or change a branch, and Administration write to change protection. The broker cannot enrol either, and it refuses to work if the owner has given the app more than was enrolled or installed it on all repositories.

Pushing stays with the protected publisher. The overnight publisher is unchanged, and its `poe/` branches cannot be assigned to an agent. The broker never falls back to `GH_TOKEN`, `gh`, stored Git credentials or SSH.

## Front end for agents

`GitHubAgentTools` in `Poe.GitHub.Identity.Mcp` offers the operations above as MCP tools. The host makes one for one agent and one assignment, and `ServeAsync` serves it over a stream. It has these tools and no others:

| Tool | Arguments | Offered to |
| --- | --- | --- |
| `github_assignment`: what the agent was given to do, and the author name and email for its commits | None | Either |
| `github_read_pull`, `github_read_reviews`, `github_read_status`: the assignment's pull request | None | Either |
| `github_check_operation`: a lost write made under this assignment | `operationId` | Either |
| `github_comment` | `on` (`issue` or `pull_request`), `text` | Either |
| `github_claim` | None | Builder with an issue |
| `github_open_draft` | `headSha`, `title`, `body` | Builder with a branch |
| `github_review` | `headSha`, `verdict` (`approve`, `request_changes` or `comment`), `body` | Reviewer |

No tool takes an agent, an assignment, a repository, a branch, a number or an address, so there is nothing to name another with. Anything else, such as a merge or a push, is not refused but missing. The audit records that the agent asked for it.

**Why MCP.** Codex, Claude and Antigravity can all use an MCP server. A command would have to prove who is calling every time, and would pass long texts through a shell. There is only the one front end.

**Who holds the keys.** The broker's process. The front end runs inside it. The agent's process has the other end of the stream, and no message on that stream can ask for a key or a token. A test runs the agent as a separate process that has only the stream.

**Who is calling.** The host decides that before it opens the stream. The agent is whoever is at the other end, and nothing in an MCP message changes it: not the client's name, not metadata, not an extra argument. The repository already has a way to know who is at the other end. For a [Rooms seat](windows-runtime.md) the host opens a pipe with a random name that admits only the seat's Windows account, then checks the account and the program that connected. The host should do the same here. The turn token of the [room tools](tools.md) does not fit: it stands for a turn in a room, and an agent with a shell could copy it to another program.

**What this does not give.** A stream does not separate two programs in the same Windows account. An agent in the broker's account can read whatever the broker can, including its store, and can use its keys. Two agents that share an account are one caller. So the constant `LiveApproved` is `false`, and until that changes the front end gives a broker no tools at all, unless its connection is marked as one that cannot reach GitHub. Only the tests can make such a mark; any other connection counts as real. This prevents a mistake. It does not stop someone who can change the program.

**One account for the builders, for now.** On 24 December 2026 the owner parked separate Windows accounts for the builder agents. They share one account, and an alias tells them apart. The alias is a label that the host gives a connection. It does not prove who is calling: Windows cannot tell apart two programs in one account, so one agent could use another's connection. This means:

- Attribution and independent review hold only as long as the agents do not act for each other. That goes for the author GitHub shows, the [attribution report](#attribution-report) and the refusal to review one's own pull request. The broker cannot notice when one agent acts for another.
- The broker still needs an account of its own that no agent uses. Whoever shares it can read or use the keys, and can read and change the store.
- `LiveApproved` stays `false`. Separate accounts come back up for a decision before going live.

Real use needs all of this first:

1. An account for the broker that no agent uses. It alone can use the keys and read or write the store.
2. Your decision on a separate account for each agent. Until then the builders share one. In both cases an agent's account has no administrator rights and none of the owner's GitHub credentials.
3. A host that opens such a pipe for one agent, admits only the account that agent runs in, gives the connection the agent's alias and an approved assignment, and closes the pipe when the assignment ends. A client may connect more than once, for example to try the server first: the host checks each connection and gives it a session of its own.
4. A small relay that the agent's MCP client starts in the agent's account. It copies its standard input and output to the pipe and holds nothing.
5. The live pilot below, and then your approval to change `LiveApproved`.

**Limits.**

- Messages follow the MCP stdio framing, one JSON message to a line, up to 256 KiB. A longer one ends the session. So does the 5,000th message, and the host decides whether to open another session.
- Up to 32 calls run at once, and answers come in the order the calls finish. The broker still makes an agent's writes one after another.
- A cancelled call gets no answer. Cancelling stops a write that has not been sent yet. One that is on its way is finished and recorded. An agent that wants it after all makes the same request again: that posts it if it was never sent, and otherwise returns the earlier result.
- Either end may close the stream at any time, and the host may also disconnect its pipe. Calls that are running then finish first, so an agent that hangs up during a write does not undo it: the same request in the next session returns the recorded result.
- `ServeAsync` returns normally when the stream is closed or disconnected, and throws `OperationCanceledException` when the host cancels it. Any other exception is a fault for the host to log. A pipe that nobody has connected to yet counts as closed, so the host waits for the connection first.
- The same request is not posted twice. The answer is then the earlier result, with a `note` that says so. To say the same thing again in the same place, the agent has to word it differently.
- Text from GitHub comes back under `untrusted`, with a note that it is data. Hidden characters are removed, and a text that looks like it holds a credential is withheld. A text over 32,832 characters is cut, and `textCut` is then `true` for that pull request or review. The longest review an agent can submit fits whole.
- Reviews stop at 64 Ki characters in all: the newest are kept, and `olderReviewsLeftOut` counts the rest.
- When the assignment ends, an open session lists no tools, and reads and new writes are refused with the broker's code. That includes a read that was under way: what it found is not handed over. The agent can still look up what it already wrote. A revoked agent cannot do that either, even if it asked before the revocation and its look-up was still waiting or under way.
- Recording evidence for the report is the host's job, so agents have no tool for it.

## What it refuses

Each refusal has a fixed code, such as `review.self` or `head.stale`. The full list is `Codes` in `Results.cs`. The main ones:

- **Identity:** an unknown or revoked agent; a missing key or one that is not the enrolled key; an installation, account or bot that differs from the enrolment; a suspended or too-wide installation.
- **Assignment:** another agent's assignment, the wrong role or repository, one that has expired, been withdrawn or used up its writes, or one approved for an earlier enrolment.
- **Approval:** one that does not match every field of the assignment, is over an hour old, or has been used before.
- **Review:** the agent's own pull request; a branch or pull request the agent was ever assigned to build, or another pull request from the same branch; a second verdict on a commit it has already reviewed; an author GitHub does not name; a fork; a closed pull request; or a commit that is no longer the head. GitHub decides who the author is, not the request. The broker compares branches and pull requests, not commits: it does not notice the agent's commits under a branch it was never given.
- **Text:** anything that looks like a credential, hidden characters, or a forged broker marker. This catches accidents, not an agent that disguises a secret on purpose. An assignment whose branch names look like a credential is refused too, and an agent that reads a pull request is not shown such a name.

GitHub numbers issues and pull requests together, so a build assignment for issue 40 also covers pull request 40. Before an agent with such an assignment reviews, the broker reads GitHub's list of every pull request ever opened from the branch under review, and refuses if one of the agent's numbers is in it. An ordinary issue or a mistyped number is never in that list and changes nothing. If the list cannot be read to the end there is no review, and if it lacks the pull request under review the result is `review.built_unverified`. `review.built_changed` means that you gave the agent something to build while the review was being checked: it can ask again.

After a review the broker reads the head again. If a push landed in between, the result is `head.moved`: the review still belongs to the commit it names, and the new commit needs another.

## When a result is lost

The broker records what it is about to do before it sends anything, and each published text ends with a marker holding the operation's id, in an HTML comment that GitHub does not display. If the answer is lost, or the program stops, the operation is **Unknown**. The broker then looks for the marker on GitHub, written by the same bot. It never sends again by itself.

If a complete list still shows nothing two minutes or more after the send, the operation is recorded as not performed. The agent may then submit it again, through every check. An identical request returns the recorded result, also after a restart. A different claim, pull request or review for a place already used is `operation.conflict`.

Another assignment does not make it safe to send again. The same write by the same agent is `operation.conflict` under any other assignment until the first one's result is known, by its operation id or by repeating the identical request. If the first one worked, only an assignment you approve after that can repeat it. What counts is the time of your approval, not when it reached the broker. A comment is the same if it has the same text and goes to the same number, whether that is called an issue or a pull request.

A review is stricter: an agent gives one verdict on a commit, whichever assignment it uses. For another verdict, for example after you dismiss one, push a new commit.

A lost draft is looked for by its branch, whatever base it has by then. If the base was changed, or a review has no time of submission, the result is `effect.mismatch`. Nothing is sent again, under any assignment, until you have looked at it and called `ClearMismatch` with the operation's id. That does not apply to a review, which needs a new commit.

A rate limit stops that agent until the time GitHub gives, up to an hour, or for a minute if it gives none. If GitHub gives several times, the latest counts. Nothing is retried. [GitHub's rate limit rules](https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api?apiVersion=2022-11-28)

## Owner setup

Only the owner does this. Use a disposable repository first.

1. Under **Settings > Developer settings > GitHub Apps**, [register one app per agent](https://docs.github.com/en/apps/creating-github-apps/registering-a-github-app/registering-a-github-app), for example `poe-codex`, `poe-claude` and `poe-antigravity`, if the names are free. Clear **Active** under Webhook and choose **Only on this account**, which [keeps the app private](https://docs.github.com/en/apps/creating-github-apps/registering-a-github-app/making-a-github-app-public-or-private).
2. Set the repository permissions below. Leave everything else, including organisation and account permissions, at **No access**.

   | Permission | Builder | Reviewer | Both |
   | --- | --- | --- | --- |
   | Contents | Read | None | Read |
   | Issues | Write | None | Write |
   | Pull requests | Write | Write | Write |
   | Commit statuses | Read | Read | Read |
   | Checks | Read | Read | Read |
   | Metadata | Read | Read | Read |

3. [Install each app](https://docs.github.com/en/apps/using-github-apps/installing-your-own-github-app) with **Only select repositories** and the one repository.
4. [Generate a private key](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/managing-private-keys-for-github-apps) for each app. Import it into protected storage that signs without giving the key back, such as a non-exportable Windows key or a key vault, then delete the downloaded file. Never put it in a worktree, a prompt, an environment variable or a command argument.
5. Compare the fingerprint in the app's settings with `Enrolment.KeyFingerprint`.
6. Note the app id, client id, installation id and repository id, and the bot's user id from `GET https://api.github.com/users/<app-name>[bot]`.

### Enrol, assign and revoke

- **Enrol** with `Enrol`: the agent's id, the values above, the permissions as a ceiling, and the role (builder, reviewer or both). An app, installation, bot account or key can never pass to another agent, even after revocation. A change is a new revision and ends every assignment made under the old one.
- **Assign** with `Assign`: one issue and branch to build, or one pull request to review. The owner approves the digest of the whole assignment. It lasts seven days at most and allows at most 20 writes. `Withdraw` ends it early.
- **Revoke** with `Revoke`: the agent is refused at once and its tokens are dropped from memory. A token already issued stays valid at GitHub until it expires, so also [suspend or uninstall the app](https://docs.github.com/en/apps/using-github-apps/reviewing-and-modifying-installed-github-apps) and delete its key. Until the agent is enrolled again, only the owner can check an operation left Unknown, on GitHub.

### What the host must supply

Not built, and needed before any use:

- Who is calling. The broker and the front end trust the `Caller` they are given. While the builders [share an account](#front-end-for-agents), the host can check only that the caller runs in that account, and the alias says which agent it should be. Proof needs separate accounts.
- An `IAppKeyStore` over protected storage. The only signer here wraps an RSA key the host has already opened. It has not been tried with a non-exportable Windows key.
- A folder for the store that no agent account can write to. Whoever can change that file can approve work.
- An account for the broker alone, and the builders' account, pipes and relay that connect the [front end](#front-end-for-agents) to each agent.

## Using it with each agent

The broker only names work that goes through it. Hosted tools keep the identity they already have, and nothing here can switch them.

| Agent | Today | To appear as its own app |
| --- | --- | --- |
| **Codex** | A local `git` or `gh` acts as whoever signed in. OpenAI's page on [GitHub reviews](https://learn.chatgpt.com/docs/third-party/github) does not say which account posts them. | Run the local CLI in the builders' shared account, without GitHub credentials, and give it the [front end](#front-end-for-agents). |
| **Claude** | Cloud scheduled tasks act [as your GitHub user](https://code.claude.com/docs/en/routines), and auto-fix replies are [posted from your account](https://code.claude.com/docs/en/claude-code-on-the-web#auto-fix-pull-requests) with a label. The [GitHub Action](https://code.claude.com/docs/en/github-actions) acts as Anthropic's shared app by default, which has Contents, Actions and Workflows write. | As for Codex. The GitHub Action also accepts a custom app, but that app needs Contents write, so do not reuse the broker's. |
| **Antigravity** | Uses whatever a local `git`, `gh` or [MCP server](https://antigravity.google/docs/ide-mcp) is given, for example a personal access token. | As for Codex, with the front end as a local MCP server. |

An agent that also holds a personal token, a `gh` sign-in or an SSH key can still act as the owner. Remove those from its profile first; the broker cannot detect them.

## Attribution report

`RecordEvidenceAsync` reads one pull request and its reviews from GitHub into the store. `Report` counts only what was read. Names, claims in text and commit metadata are never used, and nor are tokens or time spent.

| Figure | Meaning |
| --- | --- |
| Submitted, merged | Pull requests the agent's bot opened, and those since merged |
| Review rounds | Commits of its pull requests that another agent reviewed, each counted once |
| Supplementary reviews | Further reviews by the same reviewer on the same commit. Only the last verdict counts, and they are not new rounds |
| First-pass acceptance | On the first commit reviewed, at least one reviewer approved and none asked for changes, by their last verdicts |
| Change requests | Rounds in which someone asked for changes |
| Turnaround | Median time from opening to the first review, and to the merge |
| Reviews given | By reviewer, with approvals and change requests |

Limits:

- Review figures count enrolled agents only. The owner's own reviews do not start a round or change a result.
- Work under an account that no app enrolled for this repository owns is counted as unattributable. That includes the owner's reviews and everything agents posted through the owner's account before they had apps. It cannot be divided between agents afterwards.
- Once a review is dismissed GitHub no longer shows its verdict. The report keeps a verdict it has already read, and otherwise counts the review as dismissed without one.
- Deleted reviews and pull requests nobody recorded are missing from the figures.

## Not proven without a live pilot

The tests use a fake GitHub written from the documentation. These still need checking against the real one:

- **Whether an app's approval counts as a required review.** GitHub says required approvals come from people with [write permission](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches) and does not mention apps. These apps have no Contents write, so assume it does not count.
- **Whether only the owner can merge.** That depends on who else has write access and on the plan's branch rules. The broker only makes sure its own apps cannot.
- Draft pull requests in a private repository. They [depend on the plan](https://docs.github.com/en/rest/pulls/pulls?apiVersion=2022-11-28#create-a-pull-request). If GitHub opens a normal one instead, the result is `pull.not_draft`.
- Opening a pull request with only Contents read and Pull requests write.
- The exact token response: that it lists the one repository and reports `selected`, and whether it always lists Metadata.
- Whether suspending an installation stops tokens already issued, and how soon.
- The bot's commit email, `<bot id>+<app-name>[bot]@users.noreply.github.com`. GitHub documents the [form for people](https://docs.github.com/en/account-and-profile/reference/email-addresses-reference); we found it for bots only in community sources.

Known limits of the design:

- If someone else opens a pull request for code an agent wrote without a broker assignment, the broker does not know it is that agent's own work.
- A comment, pull request or review can start the repository's own workflows. The broker cannot prevent that, so check them first.
- If someone deletes a lost comment, or edits out its marker, before the broker looks, it is recorded as not performed and may be posted again.
- A lost write that GitHub shows only after the wait and after a second attempt succeeded would appear twice.

## Live pilot

The owner runs this in a new disposable repository, never a production branch. Write down the plan, the rules in force and the result of each step.

1. Protect the default branch: require a pull request, one approval, and dismissal of stale approvals. Set up a builder app and a reviewer app as above, and enrol them in a separate store.
2. Push an agent branch as the owner, with one commit using the builder's commit identity. Check how GitHub shows its author.
3. Builder: claim an issue and open a draft pull request. Check that GitHub shows the builder's bot and a draft.
4. Reviewer: request changes. Then push a new commit as the owner and approve that exact commit. Check that an approval of the old commit is refused.
5. Check that the builder cannot review its own pull request, and that GitHub also refuses its approval.
6. With a token made by hand for each app, try to merge, move a branch, change a file, change protection and read another repository. Each must be refused by GitHub. Discard the tokens.
7. Mark the pull request ready. See whether the reviewer app's approval satisfies the required review, and whether anyone but the owner can merge. The owner merges.
8. Disconnect the network during a comment, then reconcile it. Check that there is only one comment.
9. Revoke one agent and suspend its app. Check that the broker refuses it, and time how long an earlier token keeps working.
10. Uninstall both apps, delete their keys and delete the repository.

If step 6 lets anything through, or step 7 lets anyone else merge, leave the feature off.

## Tests

`dotnet run --project tests/Poe.GitHub.Identity.Tests -c Release`

Everything runs offline in a few seconds, with keys made at run time. The fake GitHub checks signatures, installations, repositories and permissions for itself, and also serves the operations the broker must never use, to show that its tokens cannot reach them. One test kills a child process between recording, sending and saving a result. The front end is tested through its stream against the same fake GitHub.
