import assert from 'node:assert/strict';
import test from 'node:test';
import { syncScheduledAlert } from './scheduled-generation-alert.mjs';

const bot = { login: 'github-actions[bot]' };
const title = 'Generate CLI Options scheduled run failed';
const repo = 'thomhurst/ModularPipelines';
const runBase = `https://github.com/${repo}/actions/runs/`;
const runUrl = `${runBase}200`;
const workflowPath = '.github/workflows/generate-cli-options.yml';
const failure = id => `Scheduled CLI option generation failed.\n\n- Run: ${runBase}${id}\n- Linux generation: failure`;
const alert = { number: 42, title, user: bot, body: failure(999) };
const environment = {
  GENERATION_EVENT: 'schedule',
  GENERATION_CONCLUSION: 'success',
  GENERATION_RUN_ID: '200',
  GENERATION_RUN_NUMBER: '20',
  GITHUB_SERVER_URL: 'https://github.com',
  GH_REPO: repo,
};

function fixture({ issues = [[alert]], comments = [[]], runs = { 999: 19 } } = {}) {
  const calls = [];
  function gh(...args) {
    calls.push(args);
    if (args[0] === 'issue') {
      return '';
    }
    const endpoint = args[1];
    if (endpoint === `repos/${repo}/issues`) {
      return JSON.stringify(issues);
    }
    if (endpoint === `repos/${repo}/issues/42/comments`) {
      return JSON.stringify(comments);
    }
    const id = endpoint.match(/\/actions\/runs\/(\d+)$/)?.[1];
    assert.ok(Object.hasOwn(runs, id), `Unexpected API call for ${endpoint}`);
    return JSON.stringify(typeof runs[id] === 'number'
      ? { run_number: runs[id], event: 'schedule', path: workflowPath }
      : runs[id]);
  }
  return {
    run: (overrides = {}) => syncScheduledAlert({ ...environment, ...overrides }, gh),
    calls,
    mutations: () => calls.filter(([command]) => command === 'issue'),
  };
}

test('successful schedule closes the legacy alert and links the recovery run', () => {
  const scenario = fixture();
  scenario.run();
  assert.deepEqual(scenario.mutations(), [[
    'issue', 'close', '42', '--reason', 'completed', '--comment',
    `Scheduled CLI option generation recovered in ${runUrl}.`,
  ]]);
});

test('successful retry clears the previous failure of the same run', () => {
  const scenario = fixture({ issues: [[{ ...alert, body: failure(200) }]], runs: {} });
  scenario.run();
  assert.deepEqual(scenario.mutations().map(args => args.slice(0, 3)), [['issue', 'close', '42']]);
});

test('a failure reported in a later comment keeps the alert open', () => {
  const scenario = fixture({
    comments: [[], [{ user: bot, body: failure(50) }]],
    runs: { 999: 19, 50: 21 },
  });
  scenario.run();
  assert.deepEqual(scenario.mutations(), []);
});

test('same-title human issues and unrelated bot issues are ignored', () => {
  const scenario = fixture({ issues: [[
    { ...alert, number: 12, user: { login: 'maintainer' } },
    { ...alert, number: 13, title: 'Another workflow failed' },
    { ...alert, number: 14, body: 'A different report.' },
    { ...alert, number: 15, pull_request: {} },
  ]] });
  scenario.run();
  assert.equal(scenario.calls.length, 1);
  assert.deepEqual(scenario.mutations(), []);
});

test('human comments cannot register a new workflow failure', () => {
  const scenario = fixture({ comments: [[{ user: { login: 'maintainer' }, body: failure(50) }]] });
  scenario.run();
  assert.equal(scenario.mutations()[0][1], 'close');
});

test('manual dispatches never touch alerts', () => {
  const scenario = fixture();
  scenario.run({ GENERATION_EVENT: 'workflow_dispatch', LINUX_RESULT: 'failure' });
  assert.deepEqual(scenario.calls, []);
});

test('failed or cancelled schedules can update an alert but cannot close it', () => {
  for (const overrides of [
    { VALIDATE_RESULT: 'failure', CATALOG_RESULT: 'skipped' },
    { LINUX_RESULT: 'cancelled' },
    { PUBLICATION_RESULT: 'failure' },
  ]) {
    const scenario = fixture();
    scenario.run({ GENERATION_CONCLUSION: undefined, ...overrides });
    const [mutation] = scenario.mutations();
    assert.deepEqual(mutation.slice(0, 4), ['issue', 'comment', '42', '--body']);
    assert.ok(mutation[4].includes(`- Run: ${runUrl}`));
  }
});

test('a completion event without a successful conclusion never closes an alert', () => {
  for (const conclusion of ['failure', 'cancelled', 'skipped', undefined]) {
    const scenario = fixture();
    scenario.run({ GENERATION_CONCLUSION: conclusion });
    assert.deepEqual(scenario.calls, []);
  }
});

test('a success with no alert has nothing to close', () => {
  const scenario = fixture({ issues: [[]] });
  scenario.run();
  assert.deepEqual(scenario.mutations(), []);
});

test('a same-title alert that references another workflow is left open', () => {
  const scenario = fixture({
    runs: { 999: { event: 'schedule', path: '.github/workflows/other.yml', run_number: 19 } },
  });
  scenario.run();
  assert.deepEqual(scenario.mutations(), []);
});

test('a failed schedule creates a new issue when an alert is absent', () => {
  const scenario = fixture({ issues: [[]] });
  scenario.run({ GENERATION_CONCLUSION: undefined, LINUX_RESULT: 'failure' });
  assert.deepEqual(scenario.mutations()[0].slice(0, 4), ['issue', 'create', '--title', title]);
});
