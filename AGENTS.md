# Repository guidance

ModularPipelines is a C# pipeline framework with dependency-driven, parallel modules.

## Build and test

- Use the SDK pinned in `global.json`.
- [Directory.Build.props](Directory.Build.props) enables preview C#, including collection-expression arguments such as `[with(StringComparer.Ordinal), ...]`. The pinned SDK compiles this syntax and `dotnet format` emits it. Verify syntax concerns with that toolchain rather than older language-version assumptions.
- Run every local `dotnet` command through `scripts/Invoke-AgentDotNet.ps1`, in-process as below. From another shell, use `pwsh -Command "& scripts/Invoke-AgentDotNet.ps1 ..."`; `pwsh scripts/Invoke-AgentDotNet.ps1 ...` loses array binding.
- The guard enforces `-TimeoutSeconds` (default 600) and a memory limit. Allow any outer execution timeout at least 30 seconds beyond `-TimeoutSeconds`. On exit `124` (timeout) or `137` (memory limit), report the validation limit and defer the expensive check to CI; do not automatically raise limits and retry.
- To save guarded child stdout/stderr to evidence, pass `-LogPath <evidence-directory>/<check>.log`; see the [guard's help examples](scripts/Invoke-AgentDotNet.ps1). This creates parent directories and overwrites the combined UTF-8 log, with child output going to the log. PowerShell redirection around the script (`*>`) does not capture the child's native output handles.
- Build the affected solution: `ModularPipelines.slnx` for core, `ModularPipelines.Tests.slnf` for core plus tests, or `src/ModularPipelines.<Tool>/ModularPipelines.<Tool>.slnx` for one integration (including its tests when present). Analyzer and example solutions are available for those areas.
- Do not build or format `ModularPipelines.All.slnx`, or execute `src/ModularPipelines.Build`: these can exhaust workstation resources. A full build requires an explicit human request and sufficient capacity. Validate build-pipeline changes by building only its project.
- Run the relevant TUnit executable test project. For focused runs, append `--treenode-filter` and one pattern after `--`, such as `/*/*/MyTests/*`; combine patterns only with TUnit OR parentheses, such as `/*/*/(ClassA)|(ClassB)/*`.
- For focused command tests within the default memory budget, follow [command validation](scripts/CommandTestValidation.md).
- Keep integration tests in their matching `ModularPipelines.<Tool>.UnitTests` project; do not add integration references to the core unit tests.

```powershell
& scripts/Invoke-AgentDotNet.ps1 -SingleNode `
  -DotNetArguments @('build', 'ModularPipelines.slnx', '-c', 'Release')

& scripts/Invoke-AgentDotNet.ps1 `
  -DotNetArguments @('run', '--project', 'test/ModularPipelines.UnitTests/ModularPipelines.UnitTests.csproj', '--framework', 'net11.0', '--', '--coverage', '--coverage-output-format', 'cobertura')

# Format changed C# files before committing code changes. `whitespace --folder`
# skips loading the MSBuild workspace, so it takes seconds rather than minutes.
$changed = @(git diff --name-only --diff-filter=ACMRT origin/main -- '*.cs') +
  @(git ls-files --others --exclude-standard -- '*.cs')
if ($changed) {
  & scripts/Invoke-AgentDotNet.ps1 `
    -DotNetArguments (@('format', 'whitespace', '--folder', '--include') + $changed)
}
```

- For scoped style/analyzer fixes and the IDE0130 apply-mode failure, follow [the formatting guide](scripts/Formatting.md).
- CI scopes formatting and analyzer checks to changed files; see [the .NET workflow](.github/workflows/dotnet.yml) for the commands and severity levels. Those checks also cover style and analyzer fixes that `whitespace` does not apply. For `tools/ModularPipelines.OptionsGenerator/` changes, also run its formatting verification step locally before pushing.
- For documentation changes, use the Node version range in `docs/package.json` and run `yarn install` and `yarn build` from `docs/`.

## Releasing

- The [Release Draft workflow](.github/workflows/release-draft.yml) keeps a draft ready for main. To release, run it on main with **Freeze the draft for publication** selected. Wait for the run summary to link the frozen draft. Open that draft to choose the version and edit the notes. Confirm the draft targets the intended main commit, then publish it in GitHub. The Publish button can bypass the freeze, so use it only after the workflow confirms the handoff.
- On a managed draft, a higher unused tag overrides the suggested patch. Keep the hidden `<!-- release-draft -->` marker when saving changes to a managed draft. Keep `<!-- release-draft-frozen -->` when saving changes to a frozen draft. To resume refreshes without publishing, replace the frozen marker with the managed marker.
- For a prerelease, choose a prerelease tag such as `v4.1.0-rc.1` and select GitHub’s prerelease checkbox. Publishing creates the tag and triggers [the .NET workflow](.github/workflows/dotnet.yml) to validate the tagged commit and publish to NuGet. The `Production` environment must allow release tags (for example `v*`) as well as `main`. Publish from the frozen draft so GitHub creates the release and version tag together.
- Release notes are generated with the categories in [release.yml](.github/release.yml). Label a pull request `breaking` for a breaking change, or `ignore-for-release` to leave it out. Label dependency pull requests `dependencies` to group them under Dependencies.

## Code constraints

- Tool options are generated by `tools/ModularPipelines.OptionsGenerator/`. Fix the scraper or generator, preferably its generic logic, and regenerate; never hand-edit generated options, including during review or simplification.
- Current tool output is authoritative, even when regeneration breaks an earlier API. Do not preserve generated APIs with handwritten shims, aliases, obsolete forwarding members, or manual extension files.
- Generated CLI integration packages do not maintain `PublicAPI.Shipped.txt` or `PublicAPI.Unshipped.txt`. Do not create, synchronize, stage, or repair these baselines in generated-options PRs; validate generated output through builds, tests, and command coverage instead. Core and handwritten-package API tracking remains in place.
- Library code under `src/` uses `ConfigureAwait(false)`; tests need not.
- MP0016's token tracking is deliberately bounded by [its documented scope](docs/docs/how-to/analyzers.md#mp0016-scope) and lives only in `CancellationTokenFlow.cs`. A review finding or issue about a shape listed there as not followed is by design: do not implement it, add tracking for it, or file an issue.
- MP0013 counts a module registration wherever it appears, per [its documented scope](docs/docs/how-to/analyzers.md#mp0013-scope). It deliberately does not analyse whether the registering code runs (reachability, callback or command-action invocation, dead branches): do not implement that, add tracking for it, or file an issue.

## Pull request maintenance

- Bundle open issues that overlap or touch similar functionality into one PR instead of opening one PR per issue, as long as the diff stays coherent and reviewable. Before starting an issue, search for such companions. Deliver each bundled issue in full, with its own tests and its own `Closes #<N>` line. Keep unrelated work in separate PRs. Details: [Related issues](.agents/skills/issue-pr-loop/SKILL.md#related-issues).
- Changes that only edit documentation (including agent instructions and skills), code comments, or both can be pushed straight to `main` without a PR or review cycle, including when that bypasses the PR and status-check rules on `main`. Read the full diff first: every changed line must be documentation text or a comment. Comments that tools act on (such as `// @ts-ignore` or `// ReSharper disable`), docs-site code, configuration and dependencies, and workflow files are not included. Run the checks that cover the changed files first (for example the docs build, or a compile for XML doc comments), rebase on the latest `origin/main`, and never force-push. A change that also touches anything else goes through a PR.
- Open every agent-created PR as a draft (`gh pr create --draft`) and follow the [issue-pr-loop draft review lifecycle](.claude/skills/issue-pr-loop/references/draft-review.md) without starting the queue. Mark it ready (`gh pr ready <N>`) only after Claude and Codex approve the current head and every finding is dispositioned, then immediately arm native auto-merge with `scripts/Enable-AutoMerge.ps1 -Pr <N>`; drafts run no build/test CI, so readiness spends CI once on the approved head. Never mark ready just to start CI, never arm a draft, and never call `gh pr merge --auto` directly.
- The [Generate CLI Options publisher](.github/workflows/generate-cli-options.yml) enables native squash auto-merge for its published commit on PRs targeting the default branch. Required CI checks and [approval of the published commit](scripts/AutoMerge.md) gate the merge. Reviewer verdicts and manual conversation clearance are optional for these generated PRs.
- Close a conflicting or defective autogenerated CLI options PR; never rebase it, resolve its conflicts, or patch it in place. Regenerate from the latest `main` using the [Generate CLI Options workflow](.github/workflows/generate-cli-options.yml), confirm the fresh replacement PR, and link it to the closed PR; if regeneration produces no changes, record that result.
- For a defect (failing checks or correctness/review issues), before regenerating, raise or reuse linked issues against the responsible scraper or generator in `tools/ModularPipelines.OptionsGenerator/` with the affected CLI, failure evidence, and expected output, and fix the generator separately.
- Whenever any PR is closed, cancel its queued, waiting, and running CI jobs/workflow runs, including runs for superseded commits, and verify that no pending work remains. Scope cancellation to the closed PR; preserve unrelated runs and replacement generation.
- Every review cycle, check both review threads (`pulls/<N>/reviews`, `pulls/<N>/comments`, GraphQL `reviewThreads`) and PR conversation comments (`issues/<N>/comments`). Reviewers differ: Claude often posts its review as a conversation comment, while other agents use review threads. A finding on either surface needs a disposition before merge.
- Resolve each PR review thread, whether a human or a bot opened it, as soon as you have dispositioned it: the fix is pushed to the PR head and your reply names the commit, or your reply pushes back on the finding with evidence. Leave a thread open only while it has no disposition. If the reviewer replies after your disposition, unresolve the thread and handle the reply. Reply to review-body findings and request re-review when a changes-requested review is outstanding; do not dismiss reviews to bypass approval requirements.

## Autonomous self-improvement

Treat every problem you notice as work to act on, whether you find it while testing, developing, reading code, reviewing, or doing anything else. Examples include bugs, flaky or failing tests, incorrect docs, misleading comments, broken tooling, and gaps in these instructions.

- If the fix is trivial and low-risk, fix it as part of the current work and mention it in the PR description.
- If the fix is out of scope for the current work, raise a GitHub issue at the point you discover it so it can be fixed later. Include what you saw, where you saw it (file and line, command, or CI run), how to reproduce it, and the expected behavior. Search existing issues first, and add to a matching issue instead of opening a duplicate. Write it as [Writing issues](#writing-issues) describes.
- Do not ignore a problem because it existed before your change or is unrelated to it.

Keep agent guidance focused on non-obvious repository constraints. Link to existing
configuration or scripts instead of duplicating their contents.

### Writing issues

Every issue must be understood by a reader who has never seen ModularPipelines, from its title and first paragraph alone. This matters most in another project's repository: its maintainers do not know our code, terms or constraints, and an issue they cannot follow gets ignored or closed.

- **Title:** the observed problem or the requested capability in that project's own API terms, for example "`BasicPublishAsync` rejects `ReadOnlyMemory<byte>` header values". No ModularPipelines names or shorthand.
- **Summary first:** open with two or three plain sentences: what happens, what you expected, and why a user of that project would care. Details come after.
- **Their vocabulary, not ours:** do not use ModularPipelines's internal type, component or decision names, or our own targets and budgets; say what the code does instead. Use the project's issue template when it has one.
- **Short sections:** Summary, Reproduction, Expected and actual, Environment (exact versions); for a feature, Proposal instead of Expected and actual. The reproduction is minimal and self-contained, never needs ModularPipelines, and source links are pinned to the tag you checked.
- **One ask, stated once:** one problem per issue. End with a direct question or request, not a menu of options.
- **Cut what the maintainer does not need to act:** investigation narrative, hedging, our workarounds, local paths, worktree names, internal CI details. Mention ModularPipelines once, at the end, with a link to the tracking issue.
- **Check before filing:** search the project's open and closed issues, and its `main` branch and unreleased release notes, not only the version we use.
- **Reread as the maintainer:** could they tell within 30 seconds what is wrong and what you are asking? If a maintainer says an issue is unclear, rewrite the body in place, then reply with a short plain summary.

When a parked intermittent failure recurs, link the failing run on its issue and remove `on-hold` so the [issue/PR loop](.claude/skills/issue-pr-loop/SKILL.md) can pick it up again.
