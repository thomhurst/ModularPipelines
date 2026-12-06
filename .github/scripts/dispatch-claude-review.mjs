import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

export function dispatchReview({ repository, workflow_run: run }, gh) {
  if (run?.event !== 'pull_request' || run.conclusion !== 'success'
    || run.path !== '.github/workflows/claude-review-request.yml') return;

  const number = /^Claude review request #([1-9][0-9]*)$/.exec(run.display_title)?.[1];
  if (!number || !/^[0-9a-f]{40}$/.test(run.head_sha)) return;

  // A source run can supply a PR number through its title. Bind it to the
  // fork, branch, and commit recorded by GitHub before using a write token.
  const repo = repository.full_name;
  const pr = JSON.parse(gh(['api', `repos/${repo}/pulls/${number}`]));
  if (pr.state !== 'open' || pr.base.repo.full_name !== repo
    || !pr.head.repo || pr.head.repo.id !== run.head_repository?.id
    || pr.head.ref !== run.head_branch || pr.head.sha !== run.head_sha
    || pr.user.login === 'dependabot[bot]' || pr.head.ref.startsWith('renovate/')) return;

  gh(['workflow', 'run', 'claude-code-review.yml', '--repo', repo, '--ref', repository.default_branch,
    '-f', `pr_number=${number}`, '-f', `head_sha=${pr.head.sha}`]);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const event = JSON.parse(readFileSync(process.env.GITHUB_EVENT_PATH, 'utf8'));
  dispatchReview(event, args => execFileSync('gh', args, { encoding: 'utf8' }));
}
