#!/usr/bin/env pwsh
# Assert-PrGreen.ps1
# Fail-closed merge gate for the issue-pr-loop skill.
#
# Default mode exits 0 ONLY when PR #<N> is provably safe to merge now:
#   - state OPEN and not a draft
#   - mergeable == MERGEABLE
#   - mergeStateStatus == CLEAN
#   - every status check is terminal AND passing (CheckRun: status=COMPLETED and
#     conclusion in SUCCESS/SKIPPED/NEUTRAL; StatusContext: state=SUCCESS), ignoring
#     checks of a cancelled run that a later run of the same workflow superseded
#     or a trusted exact-head Claude recovery replaced
#   - no current-head top-level review has actionable finding headings, unless
#     the trusted review workflow posts an exact-head CLEAR verdict
#   - no unresolved review threads
#
# -ForAutoMerge mode is the gate for arming native auto-merge (Enable-AutoMerge.ps1).
# GitHub then waits for the required checks itself, so CI may still be pending or not
# yet started, and mergeStateStatus need not be CLEAN. It still denies drafts, conflicts,
# failed or cancelled checks, a missing or unfinished `claude-review` check, a current
# head without a CLEAR Claude Code Review verdict, actionable reviews, and unresolved
# review threads.
#
# Any other state — pending/queued/in-progress checks, an empty rollup, a failed
# check, an unresolved thread, or an API hiccup — exits 1 so the caller MUST NOT
# merge. The default on uncertainty is DENY.
#
# Why this exists: configured branch protection can cover only a subset of the
# repository's merge requirements. The local merge workflow enforces all applicable
# checks and review dispositions beyond that protection: the skill assesses review
# findings and required approvals, and the wrapper calls this deterministic gate
# immediately before `gh pr merge`, merging only if it exits 0.
#
# Usage: pwsh scripts/Assert-PrGreen.ps1 -Pr 1234 [-Repo owner/name] [-ForAutoMerge] [-Json]
# Exit:  0 = safe to merge (or arm); 1 = DO NOT MERGE (reason printed to stderr).

[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$Pr,
    [string]$Repo,
    [switch]$ForAutoMerge,
    [switch]$Json
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'AssertPrGreenReviewHeuristics.ps1')

function Deny([string]$reason) {
    [Console]::Error.WriteLine("DO NOT MERGE #${Pr} -- $reason")
    exit 1
}

$repoArgs = @()
if ($Repo) { $repoArgs = @('--repo', $Repo) }

# Re-fetch fresh — survey output goes stale within seconds.
$raw = gh pr view $Pr @repoArgs --json number,state,isDraft,mergeable,mergeStateStatus,statusCheckRollup,commits,headRefOid,headRefName 2>$null
if ($LASTEXITCODE -ne 0) { Deny "gh pr view failed (exit $LASTEXITCODE)" }
try {
    $view = $raw | ConvertFrom-Json
}
catch {
    Deny "could not parse PR state: $($_.Exception.Message)"
}

if ($view.state -ne 'OPEN') { Deny "state=$($view.state) (need OPEN)" }
if ($view.isDraft) { Deny "PR is a draft; mark it ready after review approval so CI runs" }
if ($view.mergeable -ne 'MERGEABLE') { Deny "mergeable=$($view.mergeable) (need MERGEABLE)" }
if (-not $ForAutoMerge -and $view.mergeStateStatus -ne 'CLEAN') { Deny "mergeStateStatus=$($view.mergeStateStatus) (need CLEAN)" }

$checks = @($view.statusCheckRollup | Where-Object { $null -ne $_ })
if ($checks.Count -eq 0) {
    Deny "statusCheckRollup is empty -- no checks registered yet; refusing to merge blind"
}

if ($Repo) {
    $owner, $name = $Repo -split '/', 2
}
else {
    $nwo = gh repo view --json nameWithOwner --jq '.nameWithOwner' 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $nwo) { Deny "could not resolve repo for review checks" }
    $owner, $name = $nwo.Trim() -split '/', 2
}

# Read runs only when a check was cancelled; see Remove-SupersededRunChecks.
$runs = @{}
if (@($checks | Where-Object { $_.conclusion -eq 'CANCELLED' }).Count -gt 0) {
    foreach ($runId in @($checks | ForEach-Object { Get-CheckRunId $_ } | Where-Object { $null -ne $_ } | Sort-Object -Unique)) {
        $runRaw = gh api "repos/$owner/$name/actions/runs/$runId" --jq '{workflow_id, conclusion, run_started_at}' 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        try { $run = $runRaw | ConvertFrom-Json } catch { continue }
        if ($null -eq $run.run_started_at) { continue }
        $runs[$runId] = @{
            Workflow  = $run.workflow_id
            Cancelled = $run.conclusion -eq 'cancelled'
            Started   = ConvertTo-UtcDateTimeOffset $run.run_started_at
        }
    }
    $checks = @(Remove-SupersededRunChecks -Checks $checks -Runs $runs)
}

$headCommit = @($view.commits | Where-Object { $null -ne $_ }) | Select-Object -Last 1
$headCommittedAt = if ($headCommit) { ConvertTo-UtcDateTimeOffset $headCommit.committedDate } else { $null }

# gh pr view's latestReviews selection leaves commit.oid empty. Request it
# explicitly and paginate the connection before authenticating workflow verdicts.
$reviewQuery = 'query($owner:String!,$repo:String!,$pr:Int!,$endCursor:String){repository(owner:$owner,name:$repo){defaultBranchRef{name} pullRequest(number:$pr){latestReviews(first:100,after:$endCursor){pageInfo{hasNextPage endCursor} nodes{id author{login} submittedAt body state commit{oid}}}}}}'
$reviewsRaw = gh api graphql --paginate --slurp -f "query=$reviewQuery" -F "owner=$owner" -F "repo=$name" -F "pr=$Pr" 2>$null
if ($LASTEXITCODE -ne 0) { Deny "could not fetch latest reviews (exit $LASTEXITCODE)" }
try {
    $reviewPages = @($reviewsRaw | ConvertFrom-Json)
    if ($reviewPages.Count -eq 0) { throw 'Latest-review response contained no pages.' }
    $defaultBranch = $reviewPages[0].data.repository.defaultBranchRef.name
    $latestReviews = @(
        foreach ($page in $reviewPages) {
            $connection = $page.data.repository.pullRequest.latestReviews
            if ($null -eq $connection) { throw 'Latest-review response did not contain the requested PR.' }
            $connection.nodes | Where-Object { $null -ne $_ }
        }
    )
}
catch {
    Deny "could not parse latest reviews: $($_.Exception.Message)"
}

# Top-level review comments are not review threads, so GitHub does not expose a
# resolved flag for them. Fail closed on common review-finding shapes instead
# of treating a COMMENTED review as automatically safe. A stale Claude review
# from before the current head commit is ignored only when the current-head
# claude-review check completed green.
$requestedChanges = @($latestReviews | Where-Object { $_.state -eq 'CHANGES_REQUESTED' })
if ($requestedChanges.Count -gt 0) {
    $authors = ($requestedChanges | ForEach-Object { $_.author.login }) -join ', '
    Deny "latest review requests changes from: $authors"
}

$actionableReviews = @()
$workflowRuns = $null
$workflowChecks = @()
$reviewChecks = @($checks)
$needsReviewRecovery = @($checks | Where-Object { $_.name -eq 'claude-review' -and $_.conclusion -eq 'CANCELLED' }).Count -gt 0
foreach ($review in $latestReviews) {
    if ($review.state -ne 'COMMENTED') { continue }
    if (Test-StaleBotReviewCanBeIgnored -Review $review -HeadCommitCommittedAt $headCommittedAt -Checks $checks) {
        continue
    }

    $body = [string]$review.body
    $reason = Get-ActionableReviewBodyReason -Body $body
    # Dispatch and pull_request_target checks can belong to the base ref.
    # Fetch its actual workflow jobs before deciding whether its verdict is trusted.
    # Auto-merge and cancelled-check recovery also need provenance for clean reviews.
    if (($reason -or $needsReviewRecovery -or $ForAutoMerge) -and $review.author.login -match '^github-actions(?:\[bot\])?$' -and
        [string]$review.commit.oid -eq [string]$view.headRefOid -and
        -not (Test-TrustedBotClearVerdict -Review $review -HeadSha $view.headRefOid -Checks $reviewChecks)) {
        try {
            if ($null -eq $workflowRuns) {
                $workflowRuns = @(
                    foreach ($workflowEvent in @('workflow_dispatch', 'pull_request_target')) {
                        $runsRaw = gh api --paginate --slurp "repos/$owner/$name/actions/workflows/claude-code-review.yml/runs?event=$workflowEvent&status=success&per_page=100" 2>$null
                        if ($LASTEXITCODE -ne 0) { throw "Could not fetch $workflowEvent runs (exit $LASTEXITCODE)." }
                        ($runsRaw | ConvertFrom-Json).workflow_runs
                    }
                )
            }
            $submittedAt = ConvertTo-UtcDateTimeOffset $review.submittedAt
            foreach ($run in $workflowRuns) {
                if ($run.display_title -cne "Claude review #$Pr") { continue }
                if ($run.event -eq 'workflow_dispatch' -and
                    (-not $defaultBranch -or $run.head_branch -cne $defaultBranch -or
                        $run.head_repository.full_name -ne "$owner/$name")) { continue }
                if ($run.event -eq 'pull_request_target' -and $run.head_sha -ne $view.headRefOid) { continue }
                $createdAt = ConvertTo-UtcDateTimeOffset $run.created_at
                $updatedAt = ConvertTo-UtcDateTimeOffset $run.updated_at
                if ($null -eq $submittedAt -or $null -eq $createdAt -or $null -eq $updatedAt -or
                    $createdAt -gt $submittedAt -or $updatedAt -lt $submittedAt) { continue }
                $jobsRaw = gh api --paginate --slurp "repos/$owner/$name/actions/runs/$($run.id)/jobs?per_page=100" 2>$null
                if ($LASTEXITCODE -ne 0) { throw "Could not fetch review jobs (exit $LASTEXITCODE)." }
                $jobs = @(($jobsRaw | ConvertFrom-Json).jobs)
                $verifiedChecks = @(ConvertTo-WorkflowReviewChecks -Run $run -Jobs $jobs)
                $workflowChecks += $verifiedChecks
                $reviewChecks += $verifiedChecks
            }
        }
        catch {
            Deny "could not verify workflow review: $($_.Exception.Message)"
        }
    }
    if ($reason -and -not (Test-TrustedBotClearVerdict `
            -Review $review `
            -HeadSha ([string]$view.headRefOid) `
            -Checks $reviewChecks)) {
        $actionableReviews += "$($review.author.login): $reason"
    }
}
if ($actionableReviews.Count -gt 0) {
    Deny ("latest top-level review comment has actionable finding(s): " + ($actionableReviews -join '; '))
}

# Authenticate dispatched reviews before checking cancelled statuses: recovery jobs
# can live on main and therefore never appear in this PR head's check rollup.
$checks = @(Restore-RecoveredReviewChecks -Checks $checks -Runs $runs -Reviews $latestReviews `
        -WorkflowChecks $workflowChecks -HeadSha $view.headRefOid)
# Dispatch jobs report against the default branch. Accept their review check
# when the PR rollup has none, while still evaluating every check it does have.
if ($ForAutoMerge -and -not @($checks | Where-Object { $_.name -eq 'claude-review' })) {
    foreach ($workflowCheck in $workflowChecks) {
        if (Test-CurrentHeadClaudeClear -Reviews $latestReviews -HeadSha $view.headRefOid -Checks @($workflowCheck)) {
            $checks += $workflowCheck
            break
        }
    }
}
$bad = @(Get-CheckGateFailures -Checks $checks -ForAutoMerge:$ForAutoMerge)
if ($bad.Count -gt 0) {
    Deny ("checks not green: " + ($bad -join '; '))
}

# Arming hands the merge to GitHub, which cannot read review bodies. Require the
# current head's own CLEAR verdict; readiness does not re-run the review.
if ($ForAutoMerge -and -not (Test-CurrentHeadClaudeClear -Reviews $latestReviews -HeadSha $view.headRefOid -Checks $checks)) {
    Deny "no CLEAR Claude Code Review verdict for head $($view.headRefOid); dispatch claude-code-review.yml with pr_number=$Pr if the review run failed"
}

# Unresolved review threads block merge even when a review's state is COMMENTED.
$query = 'query($owner:String!,$repo:String!,$pr:Int!,$after:String){repository(owner:$owner,name:$repo){pullRequest(number:$pr){reviewThreads(first:100,after:$after){pageInfo{hasNextPage endCursor} nodes{isResolved}}}}}'
$unresolved = 0
$after = $null
$seenCursors = @{}
do {
    $graphqlArgs = @(
        'api',
        'graphql',
        '-f', "query=$query",
        '-F', "owner=$owner",
        '-F', "repo=$name",
        '-F', "pr=$Pr"
    )
    if ($after) { $graphqlArgs += @('-f', "after=$after") }

    $threadsRaw = & gh @graphqlArgs 2>$null
    if ($LASTEXITCODE -ne 0) { Deny "could not fetch review threads (exit $LASTEXITCODE)" }
    try {
        $reviewThreads = ($threadsRaw | ConvertFrom-Json).data.repository.pullRequest.reviewThreads
    }
    catch {
        Deny "could not parse review threads: $($_.Exception.Message)"
    }
    if ($null -eq $reviewThreads) { Deny "review-thread response did not contain the requested PR" }

    $unresolved += @($reviewThreads.nodes | Where-Object { -not $_.isResolved }).Count
    if ($reviewThreads.pageInfo.hasNextPage) {
        $endCursor = [string]$reviewThreads.pageInfo.endCursor
        if (-not $endCursor) { Deny "review-thread response has another page but no cursor" }
        if ($seenCursors.ContainsKey($endCursor)) { Deny "review-thread pagination repeated cursor '$endCursor'" }
        $seenCursors[$endCursor] = $true
        $after = $endCursor
    }
    else {
        $after = $null
    }
}
while ($after)

if ($unresolved -gt 0) { Deny "$unresolved unresolved review thread(s)" }

if ($Json) {
    [pscustomobject]@{ headRefOid = $view.headRefOid; headRefName = $view.headRefName } | ConvertTo-Json -Compress
}
else {
    if ($ForAutoMerge) {
        Write-Host "OK #${Pr} -- MERGEABLE, no failed checks, Claude review CLEAR for head, no unresolved threads. Safe to arm auto-merge."
    }
    else {
        Write-Host "OK #${Pr} -- MERGEABLE, CLEAN, $($checks.Count) check(s) green, no unresolved threads. Safe to merge."
    }
}
exit 0
