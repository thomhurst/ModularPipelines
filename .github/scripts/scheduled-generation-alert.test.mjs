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
const orderedFailure = (id, number, attempt) => failure(id)
  .replace(`- Run: ${runBase}${id}`, `- Run: ${runBase}${id}\n- Run number: ${number} (attempt ${attempt})`);
const alert = {
  number: 42, title, user: bot, body: failure(999), created_at: '2026-12-06T05:00:00Z',
};
const currentRun = {
  run_number: 20, run_attempt: 2, event: 'schedule', path: workflowPath,
  status: 'completed', conclusion: 'success', created_at: '2026-12-07T05:00:00Z',
};
const environment = {
  GENERATION_EVENT: 'schedule',
  GENERATION_CONCLUSION: 'success',
  GENERATION_RUN_ID: '200',
  GENERATION_RUN_NUMBER: '20',
  GENERATION_RUN_ATTEMPT: '2',
  GITHUB_SERVER_URL: 'https://github.com',
  GH_REPO: repo,
};

function fixture({
  issues = [[alert]], comments = [[]], runs = { 999: 19 }, recovery = currentRun,
  successfulRuns = [{ workflow_runs: [] }],
} = {}) {
  const workflowRuns = { 200: recovery, ...runs };
  const calls = [];
  function gh(...args) {
    calls.push(args);
    if (args[0] === 'issue') {
      return '';
    }
    const endpoint = args[1];
    if (endpoint === `repos/${repo}/actions/workflows/generate-cli-options.yml/runs`) {
      assert.deepEqual(args.slice(2), [
        '--method', 'GET', '--paginate', '--slurp', '-f', 'event=schedule',
        '-f', 'status=success', '-F', 'per_page=100',
      ]);
      if (successfulRuns instanceof Error) {
        throw successfulRuns;
      }
      return JSON.stringify(successfulRuns);
    }
    if (endpoint === `repos/${repo}/issues`) {
      return JSON.stringify(issues);
    }
    if (endpoint === `repos/${repo}/issues/42/comments`) {
      return JSON.stringify(comments);
    }
    const id = endpoint.match(/\/actions\/runs\/(\d+)$/)?.[1];
    assert.ok(Object.hasOwn(workflowRuns, id), `Unexpected API call for ${endpoint}`);
    const run = workflowRuns[id];
    if (run instanceof Error) {
      throw run;
    }
    return JSON.stringify(typeof run === 'number'
      ? { run_number: run, event: 'schedule', path: workflowPath }
      : run);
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

test('a successful retry closes a report from an earlier attempt of the same run', () => {
  const scenario = fixture({ issues: [[{ ...alert, body: orderedFailure(200, 20, 1) }]] });
  scenario.run();
  assert.equal(scenario.mutations()[0][1], 'close');
});

test('a newer failed attempt keeps the alert open when recovery is replayed', () => {
  const scenario = fixture({
    comments: [[{ user: bot, body: orderedFailure(200, 20, 3) }]],
    recovery: { ...currentRun, run_attempt: 3, conclusion: 'failure' },
  });
  scenario.run();
  assert.deepEqual(scenario.mutations(), []);
});

test('a same-run report at or after the successful attempt keeps the alert open', () => {
  for (const attempt of [2, 3]) {
    const scenario = fixture({ issues: [[{ ...alert, body: orderedFailure(200, 20, attempt) }]] });
    scenario.run();
    assert.deepEqual(scenario.mutations(), []);
  }
});

test('recovery leaves the alert open if a newer attempt has started', () => {
  const scenario = fixture({ recovery: { ...currentRun, run_attempt: 3, status: 'in_progress', conclusion: null } });
  scenario.run();
  assert.deepEqual(scenario.mutations(), []);
});

test('a newer failure keeps the alert open even if the run has been deleted', () => {
  const scenario = fixture({ comments: [[{ user: bot, body: orderedFailure(50, 21, 1) }]] });
  scenario.run();
  assert.deepEqual(scenario.mutations(), []);
});

test('an older failure with recorded ordering can recover without fetching the deleted run', () => {
  const scenario = fixture({ issues: [[{ ...alert, body: orderedFailure(999, 19, 1) }]], runs: {} });
  scenario.run();
  assert.equal(scenario.mutations()[0][1], 'close');
});

function missingRun() {
  return Object.assign(new Error('GitHub run not found'), { status: 1, stderr: 'gh: Not Found (HTTP 404)\n' });
}

test('a missing legacy run can recover if its report predates the recovery run', () => {
  const scenario = fixture({ runs: { 999: missingRun() } });
  scenario.run();
  assert.equal(scenario.mutations()[0][1], 'close');
});

test('a missing legacy run keeps the alert open when its report could be newer', () => {
  for (const reportDate of [currentRun.created_at, '2026-12-08T05:00:00Z', undefined]) {
    const scenario = fixture({
      comments: [[{ user: bot, body: failure(50), created_at: reportDate }]],
      runs: { 999: 19, 50: missingRun() },
    });
    scenario.run();
    assert.deepEqual(scenario.mutations(), []);
  }
});

test('an API error other than a missing run surfaces without closing the alert', () => {
  const error = Object.assign(new Error('GitHub unavailable'), { status: 1, stderr: 'gh: Server Error (HTTP 500)\n' });
  const scenario = fixture({ runs: { 999: error } });
  assert.throws(() => scenario.run(), error);
  assert.deepEqual(scenario.mutations(), []);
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
    assert.ok(mutation[4].includes(`- Run: ${runUrl}\n- Run number: 20 (attempt 2)`));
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

const failedSchedule = { GENERATION_CONCLUSION: undefined, LINUX_RESULT: 'failure' };

test('a newer scheduled success suppresses a delayed report whether an alert is open or closed', () => {
  for (const issues of [[[]], [[alert]]]) {
    const scenario = fixture({
      issues,
      successfulRuns: [
        { workflow_runs: [{ ...currentRun, id: 100, run_number: 19 }] },
        { workflow_runs: [{ ...currentRun, id: 300, run_number: 21 }] },
      ],
    });
    scenario.run(failedSchedule);
    assert.deepEqual(scenario.mutations(), []);
  }
});

test('a failure newer than the last scheduled success still opens or updates an alert', () => {
  const cases = [
    { issues: [[]], action: 'create' },
    { issues: [[alert]], action: 'comment' },
  ];
  for (const { issues, action } of cases) {
    const scenario = fixture({
      issues,
      successfulRuns: [{ workflow_runs: [
        { ...currentRun, id: 100, run_number: 19, run_attempt: 3 },
        { ...currentRun, id: 200, run_attempt: 1 },
      ] }],
    });
    scenario.run(failedSchedule);
    assert.deepEqual(scenario.mutations().map(args => args[1]), [action]);
  }
});

test('a successful retry suppresses a delayed report from an earlier attempt of the same schedule', () => {
  const scenario = fixture({
    issues: [[]],
    successfulRuns: [{ workflow_runs: [{ ...currentRun, id: 200 }] }],
  });
  scenario.run({ ...failedSchedule, GENERATION_RUN_ATTEMPT: '1' });
  assert.deepEqual(scenario.mutations(), []);
});

test('manual, unsuccessful, incomplete and unrelated runs do not suppress a failure report', () => {
  const newerRun = { ...currentRun, id: 300, run_number: 21 };
  const scenario = fixture({
    issues: [[]],
    successfulRuns: [{ workflow_runs: [
      { ...newerRun, event: 'workflow_dispatch' },
      { ...newerRun, conclusion: 'failure' },
      { ...newerRun, status: 'in_progress' },
      { ...newerRun, path: '.github/workflows/other.yml' },
    ] }],
  });
  scenario.run(failedSchedule);
  assert.deepEqual(scenario.mutations().map(args => args[1]), ['create']);
});

test('an unavailable run history surfaces before the reporter mutates any issue', () => {
  const error = new Error('GitHub unavailable');
  const scenario = fixture({ successfulRuns: error });
  assert.throws(() => scenario.run(failedSchedule), error);
  assert.deepEqual(scenario.mutations(), []);
});
