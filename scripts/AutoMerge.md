# Head approval for native auto-merge

The default branch requires `merge/approved-head` from GitHub Actions alongside the CI pipeline. GitHub evaluates the status for the commit it is considering for merge. The approval workflow publishes the status only on the full PR head SHA supplied by the maintainer. A new commit still needs an approval status even if GitHub leaves native auto-merge armed.

For handwritten PRs, review and disposition the current head, mark the PR ready, and run `pwsh scripts/Enable-AutoMerge.ps1 -Pr <number>`. The script runs the review gate, checks branch protection, dispatches approval on the default branch, and requests native squash auto-merge for that same head. If GitHub Actions cannot publish the status, inspect the dispatch run and rerun the script after correcting the failure. The generated-options publisher records approval for the exact commit it publishes and then enables native auto-merge.

## First deployment

1. After the approval workflow reaches the default branch, dispatch **Authorize auto-merge** from that branch with a reviewed, ready PR and its full head SHA. Verify that GitHub Actions published `merge/approved-head`.
2. Add `merge/approved-head` as a required status check for the default branch and select **GitHub Actions** as the source. Retain `pipeline (ubuntu-latest)`. Both arming paths require the approval rule.
3. Confirm that a reviewed PR can merge once both checks pass. Confirm that a new head with passing CI and no approval is blocked. Re-arm it through the usual review lifecycle after reviewing the new head.
