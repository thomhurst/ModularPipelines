#!/usr/bin/env pwsh
# Remove-MergedWorktrees.ps1
# Safety-net sweep for the issue-pr-loop skill: removes every worktree whose branch
# has already merged, regardless of who merged it (this loop, another agent, a human).
#
# SQUASH-SAFE DETECTION — this is the whole point:
#   A squash (or rebase) merge rewrites history, so the branch tip is NOT an ancestor
#   of main and `git merge-base --is-ancestor` reports "not merged". Ancestry is never
#   used as a merge signal for branches. GitHub's own records are, in these tiers:
#     1. merged-PR head branch name  (cheap, bulk: one `gh pr list` call)
#     2. merged-PR head tip SHA      (same call: catches detached/renamed checkouts
#                                     sitting exactly on a merged PR's tip)
#     3. detached HEAD reachable from origin/main (local, free: a detached checkout of
#                                     an old main commit — A/B baselines etc. Applied to
#                                     DETACHED worktrees only; a branch is declared
#                                     intent and needs positive PR evidence)
#     4. canonical named identity    (matching pr-<N>-* path + pr-<N> branch for a
#                                     merged PR; two independent local identifiers)
#     5. commit→PR association       (`gh api repos/../commits/<sha>/pulls`, one call
#                                     per still-unmatched worktree: survives squash
#                                     merges, branch deletion, AND the 1000-PR list
#                                     window aging out)
#     6. canonical detached identity (pr-<N>-* path only after a successful association
#                                     lookup proves the current tip has no open PR)
#     7. closed work item            (`gh api repos/../issues/<N>`, one call per item for
#                                     a worktree still unmatched whose every identity --
#                                     marker, canonical directory, branch -- is a closed
#                                     `pr-<N>`/`issue-<N>`). Catches review branches named
#                                     unlike the PR head, PRs closed unmerged, and leftover
#                                     uncommitted changes. Nothing comes back for such a
#                                     checkout, so its work is retained instead of the
#                                     directory: the branch is kept, uncommitted changes
#                                     are saved to `retained-worktrees/<item>-wip-<sha>`
#                                     (restore with `git stash apply`), and a detached
#                                     HEAD to `retained-worktrees/<SHA>`.
#
#   DELIBERATELY NOT a signal: a [gone] upstream branch. [gone] only means the remote
#   ref was deleted — which also happens when a PR is CLOSED UNMERGED and its branch
#   pruned. Treating [gone] as "merged" wrongly reaps unmerged work (verified: a closed-
#   unmerged PR's worktree got flagged). Merged-PR state is the only trustworthy signal.
#
# ORPHANED DIRECTORIES — the other half of the pile-up:
#   A failed `worktree remove` followed by `worktree prune` leaves a directory whose
#   .git file points at a gitdir that no longer exists. Such dirs are invisible to
#   `git worktree list`, so the sweep also scans the directories where worktrees are
#   known to live and reaps any dir that provably WAS a worktree of this repo. A dangling
#   .git file is direct proof. Git can remove that marker before filesystem cleanup fails,
#   so a markerless legacy dir is also eligible only when it lives directly under the
#   canonical <main>-worktrees root, is named pr-<merged-number>-*, and has no meaningful
#   file newer than the PR merge. Artifact/cache dirs and post-merge work are preserved.
#
# AGENT EVIDENCE:
#   Entries under <main checkout>-evidence/ (one folder per work item) are removed once
#   their pr-<N>/issue-<N> item is closed (merged or not) and no registered worktree
#   still uses it, under a temporary Redis reservation. Any other entry is removed once
#   its newest write is older than -EvidenceRetentionDays (default 7).
#
# Guards (never delete work):
#   - skip the main checkout and anything inside it (.claude/worktrees is harness-managed)
#   - skip locked worktrees (an agent session may still own them)
#   - reserve canonical Redis item locks before removing a candidate; preserve active or unverifiable ownership
#   - skip a branch/tip that has an OPEN PR (branch reused for active work)
#   - PRESERVE uncommitted changes and unknown ignored files (shared helper); the changes
#     of a merged PR (tiers 1, 2, 4-6) or closed work item (tier 7) move to a retained
#     branch instead, but unknown ignored files (secrets, local settings) always
#     preserve the checkout
#   - keep a merged branch that has local commits after its merged head: the checkout
#     goes, the branch stays; tier 7 never deletes a branch
#   - worktrees with NO merge evidence are kept and listed; opt in to reaping old
#     clean ones with -StaleDays <n>
#
# Run it periodically from the shared background sweep (cheap: ~3 gh calls in bulk, plus one association
# call per unmatched leftover — a set that shrinks to near-zero after the first run).
#
# Usage:  pwsh scripts/Remove-MergedWorktrees.ps1 [-Repo owner/name] [-WhatIf] [-StaleDays n] [-EvidenceRetentionDays n]
# Exit:   0 always (a sweep failure must not break the loop; problems are logged)

[CmdletBinding()]
param(
    [string]$Repo,
    [switch]$WhatIf,
    # Opt-in: also remove CLEAN worktrees with no PR evidence at all (scratch / A-B
    # checkouts, local-only fix branches) whose HEAD commit is older than this many
    # days. 0 = off. Dirty worktrees are still preserved.
    [int]$StaleDays = 0,
    # Days an agent evidence entry is kept after its newest write.
    [ValidateRange(1, 3650)]
    [int]$EvidenceRetentionDays = 7
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'WorktreeCleanup.ps1')
$repoArgs = @(); if ($Repo) { $repoArgs = @('--repo', $Repo) }

function Warn([string]$m) { [Console]::Error.WriteLine("sweep: $m") }

function Test-HasMeaningfulFileNewerThan {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][DateTimeOffset]$Cutoff
    )

    $ignoredSegments = '[\\/](?:bin|obj|node_modules|TestResults)[\\/]'
    foreach ($file in (Get-ChildItem -LiteralPath $Path -File -Recurse -Force -ErrorAction SilentlyContinue)) {
        if ($file.FullName -match $ignoredSegments) { continue }
        if ($file.LastWriteTimeUtc -gt $Cutoff.UtcDateTime) { return $true }
    }
    return $false
}

function Test-StaleSetupLock {
    param([Parameter(Mandatory)][string]$Path, [string]$Reason)

    if ($Reason -notmatch '^(?i:(PR|Issue) checkout setup)$') { return $false }
    $gitDirectory = git -C $Path rev-parse --absolute-git-dir 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $gitDirectory) { return $false }
    $lockFile = Get-Item -LiteralPath (Join-Path $gitDirectory.Trim() 'locked') -Force -ErrorAction SilentlyContinue
    # Matches the AgentLocks.ps1 TTL: no live owner can still be setting up.
    return $lockFile -and $lockFile.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddHours(-2)
}

function Remove-OrphanedDirectory {
    param(
        [Parameter(Mandatory)][string]$RepoPath,
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Reason
    )

    Invoke-WithWorktreeCleanupLocks -RepoPath $RepoPath -Worktree $Path -Orphan -Preview:$WhatIf -Action {
        if ($WhatIf) {
            Write-Host "sweep: WOULD remove orphaned dir $Path ($Reason)"
            return $false
        }

        if (-not (Remove-WorktreeDirectoryLinks -Worktree $Path -Label '(orphaned dir)')) { return $false }
        $removalPath = if ($IsWindows) { '\\?\' + ($Path -replace '/', '\') } else { $Path }
        Remove-Item -LiteralPath $removalPath -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $Path) {
            Write-Host "sweep: WARNING could not fully remove orphaned dir $Path"
            return $false
        }

        Write-Host "sweep: removed orphaned dir $Path"
        return $true
    }
}

# "Exit 0 always" is load-bearing: a sweep failure must never kill an otherwise-healthy
# loop iteration. $ErrorActionPreference is 'Stop', so any unguarded throw (a git call
# failing, an unexpected gh output shape, a null string op) would exit non-zero. Wrap the
# whole body so every such error is logged and swallowed.
try {
    # Authoritative merge signal: merged-PR head branches AND head tip SHAs (squash-safe).
    # --limit 1000 covers any realistic leftover window for the NAME tier; anything older
    # falls through to the per-commit association tier below.
    # Branch names are case-sensitive in git; every merged head OID is kept per name because
    # a branch name can be reused across PRs.
    $mergedNames = [System.Collections.Hashtable]::new([System.StringComparer]::Ordinal)
    $openNames = [System.Collections.Hashtable]::new([System.StringComparer]::Ordinal)
    $mergedOids = @{}; $mergedNumberByOid = @{}; $mergedPrByNumber = @{}; $openOids = @{}
    $rawMerged = gh pr list @repoArgs --state merged --limit 1000 --json number,mergedAt,headRefName,headRefOid 2>$null
    if ($LASTEXITCODE -ne 0) { Warn "could not list merged PRs (exit $LASTEXITCODE) -- skipping sweep this round"; exit 0 }
    foreach ($p in (($rawMerged -join "`n") | ConvertFrom-Json)) {
        if ($p.headRefName -and $p.headRefOid) {
            $name = $p.headRefName.Trim()
            if (-not $mergedNames.ContainsKey($name)) { $mergedNames[$name] = @() }
            $mergedNames[$name] += $p.headRefOid.Trim()
        }
        if ($p.headRefOid) {
            $mergedOids[$p.headRefOid.Trim()] = $true
            if ($p.number) { $mergedNumberByOid[$p.headRefOid.Trim()] = [int]$p.number }
        }
        if ($p.number) { $mergedPrByNumber[[int]$p.number] = $p }
    }

    # Open-PR head branches/tips: never remove a worktree that is actively in review.
    $rawOpen = gh pr list @repoArgs --state open --limit 1000 --json headRefName,headRefOid 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $rawOpen) { Warn 'could not list open PRs -- skipping sweep this round'; exit 0 }
    foreach ($p in (($rawOpen -join "`n") | ConvertFrom-Json)) {
        if ($p.headRefName) { $openNames[$p.headRefName.Trim()] = $true }
        if ($p.headRefOid) { $openOids[$p.headRefOid.Trim()] = $true }
    }

    # Repo slug for the per-commit association API (gh api takes no --repo flag).
    $slug = $Repo
    if (-not $slug) {
        $slug = gh repo view --json nameWithOwner --jq .nameWithOwner 2>$null
        if ($LASTEXITCODE -ne 0) { $slug = $null }
    }

    # Work-item state for tier 7 and finished evidence, one call per item. The issues
    # endpoint also serves pull requests; a merged PR is closed. $null when unreadable.
    $itemStates = @{}
    function Get-WorkItemState([string]$Number) {
        if (-not $slug) { return $null }
        if (-not $itemStates.ContainsKey($Number)) {
            $state = gh api "repos/$slug/issues/$Number" --jq .state 2>$null
            $itemStates[$Number] = if ($LASTEXITCODE -eq 0) { ($state | Out-String).Trim() } else { $null }
        }
        return $itemStates[$Number]
    }

    $mainRepo = ((git worktree list --porcelain) | Where-Object { $_ -like 'worktree *' } |
        Select-Object -First 1) -replace '^worktree ', ''
    $mainNorm = ($mainRepo -replace '\\', '/').TrimEnd('/')
    $canonicalWorktreeRoot = "$mainNorm-worktrees"

    # Refresh origin/main for the detached-reachability tier. Best-effort: a stale
    # origin/main only makes that tier MISS (safe direction), never over-delete.
    git -C $mainRepo fetch origin main --quiet 2>$null
    $mainTip = git -C $mainRepo rev-parse --verify --quiet origin/main 2>$null
    if ($LASTEXITCODE -ne 0) { $mainTip = $null }

    # Walk worktrees (porcelain: worktree / branch|detached / locked records).
    $wts = @(); $cur = $null; $branch = $null; $detached = $false; $locked = $false; $lockReason = $null
    foreach ($line in (git -C $mainRepo worktree list --porcelain)) {
        if ($line -like 'worktree *') { $cur = $line.Substring(9); $branch = $null; $detached = $false; $locked = $false; $lockReason = $null }
        elseif ($line -like 'branch *') { $branch = ($line.Substring(7) -replace '^refs/heads/', '') }
        elseif ($line -eq 'detached') { $detached = $true }
        elseif ($line -eq 'locked' -or $line -like 'locked *') { $locked = $true; $lockReason = ($line -replace '^locked ?', '') }
        elseif ($line -eq '') { if ($cur) { $wts += [pscustomobject]@{ Path = $cur; Branch = $branch; Detached = $detached; Locked = $locked; LockReason = $lockReason } }; $cur = $null }
    }
    if ($cur) { $wts += [pscustomobject]@{ Path = $cur; Branch = $branch; Detached = $detached; Locked = $locked; LockReason = $lockReason } }

    $removed = 0; $unmatched = @()
    $nowEpoch = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    foreach ($w in $wts) {
        if ($w.Path -eq $mainRepo) { continue }
        if (Test-IsDescendantPath -Path $w.Path -Parent $mainRepo) { continue } # harness-managed
        if ($w.Locked -and (Test-StaleSetupLock -Path $w.Path -Reason $w.LockReason)) {
            # The setup lock only guards checkout until Redis ownership is registered. One
            # older than the Redis TTL outlived its owner; Redis reservations below still apply.
            if ($WhatIf) { Write-Host "sweep: WOULD unlock stale setup lock: $($w.Path)" }
            else {
                git -C $mainRepo worktree unlock $w.Path 2>$null
                if ($LASTEXITCODE -eq 0) { $w.Locked = $false; Write-Host "sweep: unlocked stale setup lock: $($w.Path)" }
            }
        }
        if ($w.Locked) { Write-Host "sweep: skipping locked worktree (session may own it): $($w.Path)"; continue }
        if ($w.Branch -and $openNames.ContainsKey($w.Branch)) { continue }   # active open PR — keep

        $sha = git -C $w.Path rev-parse HEAD 2>$null
        if ($LASTEXITCODE -ne 0) { $sha = $null }

        # Tier 1: worktree still sits on the merged PR's head branch. The branch must
        # also contain that PR's head commit: a fresh branch that reuses the name after
        # a squash merge is cut from main, which never contains the old head.
        # A named branch proven to be a merged PR's own head branch also takes that PR's
        # lock identity, so a checkout with a non-canonical path and no marker can still be
        # reserved. Detached checkouts never borrow one: a fresh setup checkout of main
        # may sit on a merged tip before its owner registers.
        $why = $null; $evidenceLocks = @()
        $freshBranch = $false; $keepBranch = $false; $retainWork = $false
        $containsCommit = if ($sha) { Get-CommitAncestorPredicate -RepoPath $w.Path -Descendant $sha } else { { $false } }
        if ($w.Branch -and $sha -and $mergedNames.ContainsKey($w.Branch)) {
            $why = Get-MergedNameReason -Branch $w.Branch -MergedHeadShas $mergedNames[$w.Branch] -IsAncestor $containsCommit
            if ($why) {
                $evidenceLocks = @($mergedNames[$w.Branch] |
                    Where-Object { $mergedNumberByOid.ContainsKey($_) -and (& $containsCommit $_) } |
                    ForEach-Object { "pr-$($mergedNumberByOid[$_])" })
                # Commits after the merged head exist only on this branch: keep it.
                $keepBranch = @($mergedNames[$w.Branch] |
                    Where-Object { Test-IsAncestorCommit -RepoPath $w.Path -Ancestor $sha -Descendant $_ }).Count -eq 0
            }
        }

        if (-not $why) {
            if ($sha -and $openOids.ContainsKey($sha)) { continue }          # tip of an open PR — keep
            # A named branch with no commits beyond main is proven merged only by tier 1.
            $freshBranch = $sha -and $w.Branch -and -not $w.Detached -and
                (Test-HeadHasNoWorkBeyondMain -Repo $mainRepo -Head $sha -MainTip $mainTip)

            # Tier 2: detached or renamed checkout sitting exactly on a merged PR's tip.
            if ($sha -and -not $freshBranch -and $mergedOids.ContainsKey($sha)) { $why = 'merged PR head tip SHA' }
        }

        # Tier 3 (detached only): checkout of a commit already reachable from main —
        # A/B baselines and gate parents. A named branch never qualifies here; it needs
        # positive PR evidence so a freshly-cut work branch is never reaped.
        if (-not $why -and $sha -and $w.Detached -and $mainTip -and
            (Test-IsAncestorCommit -RepoPath $mainRepo -Ancestor $sha -Descendant $mainTip)) {
            $why = 'detached HEAD reachable from origin/main'
        }

        # Tier 4: matching canonical path and branch identities safely recognize named
        # review/rebase variants, including local-only commits that GitHub returns as 422.
        $pathPr = Get-PrNumberFromWorktreePath -Path $w.Path
        if (-not $why -and $w.Branch -and $pathPr -and $mergedPrByNumber.ContainsKey($pathPr) -and
            (Test-IsCanonicalPrWorktree -Path $w.Path -WorktreeRoot $canonicalWorktreeRoot `
                -Branch $w.Branch -PrNumber $pathPr)) {
            $why = "canonical worktree identity for merged PR #$pathPr"
        }

        # Tier 5: GitHub's commit→PR association. Survives squash merges, branch
        # deletion, and the 1000-PR list window. One API call, only for leftovers.
        $associationChecked = $false
        if (-not $why -and $sha -and $slug) {
            $assocRaw = gh api "repos/$slug/commits/$sha/pulls" 2>$null
            if ($LASTEXITCODE -eq 0) {
                $associationChecked = $true
                $assoc = if ($assocRaw) { @(($assocRaw -join "`n") | ConvertFrom-Json) } else { @() }
                if (@($assoc | Where-Object { $_.state -eq 'open' }).Count -gt 0) { continue }   # commit belongs to an open PR — keep
                $why = Get-MergedAssociationReason -Associations $assoc -Branch $w.Branch -IsAncestor $containsCommit
                if ($why -and $w.Branch) {
                    $evidenceLocks = @($assoc |
                        Where-Object { $_.merged_at -and $_.number -and $_.head.ref -ceq $w.Branch -and $_.head.sha -and (& $containsCommit $_.head.sha) } |
                        ForEach-Object { "pr-$([int]$_.number)" })
                }
            }
        }

        # Tier 6: detached review snapshots have no branch identity. Trust their canonical
        # path only after GitHub successfully confirms the current tip has no open PR.
        if (-not $why -and $w.Detached -and $associationChecked) {
            if ($pathPr -and $mergedPrByNumber.ContainsKey($pathPr) -and
                (Test-IsCanonicalPrWorktree -Path $w.Path -WorktreeRoot $canonicalWorktreeRoot `
                    -Detached -PrNumber $pathPr)) {
                $why = "canonical worktree identity for merged PR #$pathPr"
            }
        }

        # Tier 7: every work item the checkout names is closed (merged or not). Removal
        # retains its work (see header) and never deletes the branch.
        if (-not $why -and $slug) {
            try { $items = @(Get-WorktreeAgentLockNames -Worktree $w.Path -Branch ([string]$w.Branch)) }
            catch { $items = @() }
            $closedItems = @($items | Where-Object {
                $_ -cmatch '^(?:pr|issue)-(\d+)$' -and
                (Get-WorkItemState -Number $Matches[1]) -ceq 'closed'
            })
            if ($items.Count -gt 0 -and $closedItems.Count -eq $items.Count) {
                $why = "closed work item $($items -join ', ')"
                $evidenceLocks = $items
                $retainWork = $true
            }
        }

        # Opt-in stale tier: no PR evidence anywhere (never-pushed scratch). Only age
        # can justify removal, and only when the caller asked for it.
        if (-not $why -and $StaleDays -gt 0 -and $sha) {
            $commitEpoch = git -C $w.Path log -1 --format=%ct 2>$null
            if ($LASTEXITCODE -eq 0 -and $commitEpoch -and (($nowEpoch - [long]$commitEpoch) -gt ($StaleDays * 86400L))) {
                $why = "no PR evidence, HEAD commit older than $StaleDays day(s)"
            }
        }

        if (-not $why) { $unmatched += $w; continue }

        # A merged PR is a closed work item too: leftover changes move to a retained
        # branch. Tier 3 and the stale tier prove no PR, so they still preserve them.
        if ($why -like 'merged PR*' -or $why -like 'canonical worktree identity for merged PR*') { $retainWork = $true }

        Invoke-WithWorktreeCleanupLocks -RepoPath $mainRepo -Worktree $w.Path -Branch $w.Branch -LockNames $evidenceLocks -Preview:$WhatIf -Action {
            Remove-MergedWorktree -Repo $mainRepo -Worktree $w.Path -Label "($why)" -LockNames $evidenceLocks -RetainWork:$retainWork -WhatIf:$WhatIf
            # Keep the item reservation through branch cleanup so a new owner cannot
            # reuse the branch between removal and deletion.
            if (-not $WhatIf -and -not (Test-Path -LiteralPath $w.Path) -and $w.Branch -and $why -like 'merged PR*') {
                if ($keepBranch) { Write-Host "sweep: keeping branch '$($w.Branch)' (local commits after its merged head)" }
                else { git -C $mainRepo branch -D $w.Branch 2>$null }
            }
        }
        if ($WhatIf) { continue }
        if (-not (Test-Path -LiteralPath $w.Path)) {
            $removed++
        }
    }

    if ($unmatched.Count -gt 0) {
        Write-Host "sweep: keeping $($unmatched.Count) worktree(s) with no merge evidence:"
        foreach ($w in $unmatched) {
            $label = if ($w.Branch) { "[$($w.Branch)]" } else { '(detached)' }
            Write-Host "sweep:   $($w.Path) $label"
        }
        if ($StaleDays -eq 0) { Write-Host 'sweep: re-run with -StaleDays <n> to also remove clean ones older than n days.' }
    }

    # --- Orphaned directories: registration gone, directory left behind. -------------
    # Scan the sibling `<main>-worktrees` convention plus every parent directory of a
    # registered worktree outside the main checkout (never inside it — .claude/worktrees
    # is harness-managed).
    $registered = @{}
    foreach ($w in $wts) { $registered[(($w.Path -replace '\\', '/').TrimEnd('/')).ToLowerInvariant()] = $true }
    $roots = @{}
    $roots[$canonicalWorktreeRoot.ToLowerInvariant()] = $canonicalWorktreeRoot
    foreach ($w in $wts) {
        $p = ($w.Path -replace '\\', '/').TrimEnd('/')
        if ($p -eq $mainNorm -or $p.StartsWith("$mainNorm/", [System.StringComparison]::OrdinalIgnoreCase)) { continue }
        $parent = (Split-Path -Path $p -Parent) -replace '\\', '/'
        if ($parent) { $roots[$parent.ToLowerInvariant()] = $parent }
    }

    $orphansRemoved = 0
    foreach ($root in $roots.Values) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        foreach ($dir in (Get-ChildItem -LiteralPath $root -Directory -Force -ErrorAction SilentlyContinue)) {
            $norm = (($dir.FullName -replace '\\', '/').TrimEnd('/')).ToLowerInvariant()
            if ($registered.ContainsKey($norm)) { continue }
            $marker = Join-Path $dir.FullName '.git'
            if (Test-Path -LiteralPath $marker -PathType Leaf) {
                $gitdir = ((Get-Content -LiteralPath $marker -TotalCount 1) -replace '^gitdir:\s*', '') -replace '\\', '/'
                # Only reap dirs that provably WERE worktrees of THIS repo and whose
                # registration is gone. A live marker (gitdir exists) is someone else's.
                if ($gitdir -notlike "$mainNorm/.git/worktrees/*") { continue }
                if (Test-Path -LiteralPath $gitdir) { continue }
                if (Remove-OrphanedDirectory -RepoPath $mainRepo -Path $dir.FullName -Reason "dangling gitdir: $gitdir") { $orphansRemoved++ }
                continue
            }

            # A .git directory is a standalone repository, never a failed linked worktree.
            if (Test-Path -LiteralPath $marker) { continue }

            # Legacy partial removals can lose .git before deletion fails. Recover only
            # canonical PR dirs whose PR is merged and whose meaningful files all predate
            # that merge. This catches abandoned source/build remnants without deleting
            # post-merge edits that can no longer be inspected by git.
            if (-not (Test-SameNativePath -Left $root -Right $canonicalWorktreeRoot)) { continue }
            $pathPr = Get-PrNumberFromWorktreePath -Path $dir.FullName
            if (-not $pathPr -or -not $mergedPrByNumber.ContainsKey($pathPr)) { continue }
            $mergedAt = [DateTimeOffset]$mergedPrByNumber[$pathPr].mergedAt
            if (Test-HasMeaningfulFileNewerThan -Path $dir.FullName -Cutoff $mergedAt) {
                Write-Host "sweep: preserving markerless merged-PR dir with files newer than merge: $($dir.FullName)"
                continue
            }
            if (Remove-OrphanedDirectory -RepoPath $mainRepo -Path $dir.FullName -Reason "markerless remnant of merged PR #$pathPr") { $orphansRemoved++ }
        }
    }

    # Removals that a busy directory interrupted, whatever started them.
    $pendingRemoved = Complete-PendingWorktreeRemovals -Repo $mainRepo -WhatIf:$WhatIf

    # Evidence of a finished item goes with its last worktree. Work items still named by
    # a registered worktree (or one whose identity cannot be read) keep their evidence.
    $evidenceRoot = Get-AgentEvidenceRoot -MainCheckout $mainRepo
    $finished = @()
    if ($slug) {
        $activeLockNames = [Collections.Generic.List[string]]::new()
        $identitiesReadable = $true
        foreach ($w in $wts) {
            if ($w.Path -eq $mainRepo) { continue }
            # Removed above (or already gone): it no longer uses its item's evidence.
            if (-not (Test-Path -LiteralPath $w.Path)) { continue }
            try { foreach ($name in @(Get-WorktreeAgentLockNames -Worktree $w.Path -Branch ([string]$w.Branch))) { $activeLockNames.Add($name) } }
            catch { $identitiesReadable = $false }
        }
        if ($identitiesReadable) {
            $isClosed = {
                param([string]$LockName)
                $state = Get-WorkItemState -Number $LockName.Substring($LockName.IndexOf('-') + 1)
                if (-not $state) { throw "could not read state of $LockName" }
                return $state -ceq 'closed'
            }
            $finished = Remove-FinishedAgentEvidence -Root $evidenceRoot -AgentLocks (Join-Path $mainRepo 'scripts/AgentLocks.ps1') -IsClosed $isClosed -ActiveLockNames $activeLockNames.ToArray() -WhatIf:$WhatIf
        } else {
            Warn 'could not read every worktree identity -- keeping finished evidence this round'
        }
    }

    $staleRemoved = Remove-StaleAgentEvidence -Root $evidenceRoot -RetentionDays $EvidenceRetentionDays -Skip $finished -WhatIf:$WhatIf

    if (-not $WhatIf) { git -C $mainRepo worktree prune }
    Write-Host "sweep: removed $removed merged worktree(s), $orphansRemoved orphaned dir(s), $pendingRemoved pending removal(s), $($finished.Count) finished and $staleRemoved stale evidence entr(ies)."
}
catch {
    Warn "unexpected sweep error (ignored, loop continues): $_"
}
exit 0
