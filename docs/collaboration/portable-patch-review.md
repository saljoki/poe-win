# Review a patch on a Windows work laptop

Open [Poe Portable](../../src/Poe.Portable/index.html) from a local checkout in Edge or Chrome. No server, installer, provider account or administrator rights are required. Use only material permitted by your employer. The workspace is separate from installed Alpha Rooms. It never launches a CLI, changes code, or submits a review.

## Bring a change

From ordinary PowerShell in a repository you are allowed to review, create a patch for tracked changes, including staged edits.

```powershell
$patch = Join-Path $env:TEMP ("review-" + [guid]::NewGuid() + ".diff")
git diff --no-ext-diff --no-textconv --no-color --output="$patch" HEAD --
if ($LASTEXITCODE) { throw 'Could not write the patch' }
$patch
```

For a committed branch replace `HEAD` with `origin/main...HEAD`. Git excludes untracked files. Alternatively paste a small unified diff. Choose UTF-8 text and keep each patch under 256 KiB. Split larger reviews by path. Inspect binary changes, permissions and renames in Git. Check the original before relying on incomplete hunks.

## Work through the review

1. Select the patch and describe what the change is meant to do. Expand a file. Select a changed line to insert its location in Findings. A removed line cites the old side.
2. Write a concrete observation, its impact and the test you expect. You can complete the review entirely offline.
3. Optional second opinion: inspect the exact handoff text. Only if permitted, copy it to your existing approved AI app and paste the answer back. This transfers text outside Poe. Treat the patch and the response as untrusted. Verify recommendations against the source yourself.
4. Export the report for review before sharing. The report omits the raw patch, but any excerpts you put in your notes remain. Saving a workspace creates a **plaintext** file that includes the patch. Keep it in an approved private location. Open it again to resume. Close the tab when finished and remove temporary downloads or patch files according to policy.

Browser extensions, clipboard history and synced folders are outside Poe's control. No live agent is enrolled and no automatic model analysis occurs.
