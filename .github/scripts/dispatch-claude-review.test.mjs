import assert from 'node:assert/strict';
import test from 'node:test';
import { dispatchReview } from './dispatch-claude-review.mjs';

const sha = 'a'.repeat(40);
const repo = 'owner/repo';
const event = {
  repository: { full_name: repo, default_branch: 'main' },
  workflow_run: {
    event: 'pull_request', conclusion: 'success', path: '.github/workflows/claude-review-request.yml',
    display_title: 'Claude review request #42', head_sha: sha, head_branch: 'topic',
    head_repository: { id: 123 }, pull_requests: [],
  },
};
const pr = {
  state: 'open', draft: true, base: { repo: { full_name: repo } },
  head: { repo: { id: 123 }, ref: 'topic', sha }, user: { login: 'contributor' },
};

function callsFor(request, pullRequest) {
  const calls = [];
  dispatchReview(request, args => {
    calls.push(args);
    return JSON.stringify(pullRequest);
  });
  return calls;
}

const lookup = ['api', 'repos/owner/repo/pulls/42'];
test('dispatches a draft fork PR with no PR association in the source run', () => {
  assert.deepEqual(callsFor(event, pr), [
    lookup,
    ['workflow', 'run', 'claude-code-review.yml', '--repo', repo, '--ref', 'main',
      '-f', 'pr_number=42', '-f', `head_sha=${sha}`],
  ]);
});

test('ignores runs outside the source workflow contract', () => {
  for (const update of [
    { path: '.github/workflows/other.yml' },
    { event: 'workflow_dispatch' },
    { conclusion: 'failure' },
    { display_title: 'Claude review request #42 extra' },
    { head_sha: 'main' },
  ]) {
    assert.deepEqual(callsFor({ ...event, workflow_run: { ...event.workflow_run, ...update } }, pr), []);
  }
});

test('does not dispatch stale, closed, bot, or unrelated PRs', () => {
  for (const update of [
    { state: 'closed' },
    { user: { login: 'dependabot[bot]' } },
    { base: { repo: { full_name: 'elsewhere/repo' } } },
    { head: { ...pr.head, repo: null } },
    { head: { ...pr.head, repo: { id: 456 } } },
    { head: { ...pr.head, ref: 'other-branch' } },
    { head: { ...pr.head, sha: 'b'.repeat(40) } },
  ]) {
    assert.deepEqual(callsFor(event, { ...pr, ...update }), [lookup]);
  }
});

test('excludes Renovate branches even if the requested head matches', () => {
  const ref = 'renovate/package';
  const request = { ...event, workflow_run: { ...event.workflow_run, head_branch: ref } };
  assert.deepEqual(callsFor(request, { ...pr, head: { ...pr.head, ref } }), [lookup]);
});
