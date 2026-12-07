import { execFileSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';

const bot = 'github-actions[bot]';
const title = 'Generate CLI Options scheduled run failed';
const failureHeading = 'Scheduled CLI option generation failed.';
const workflowFile = 'generate-cli-options.yml';
const workflowPath = `.github/workflows/${workflowFile}`;

function failureRunId(body, runBase) {
  const lines = body?.split(/\r?\n/) ?? [];
  if (lines[0] !== failureHeading) {
    return null;
  }
  const prefix = `- Run: ${runBase}`;
  const runLine = lines.find(line => line.startsWith(prefix));
  const id = runLine?.slice(prefix.length);
  return /^\d+$/.test(id ?? '') ? id : null;
}

function getRun(gh, repoPath, id) {
  try {
    return JSON.parse(gh('api', `${repoPath}/actions/runs/${id}`));
  } catch (error) {
    if (error.status === 1 && /\(HTTP 404\)\s*$/.test(error.stderr ?? '')) {
      return null;
    }
    throw error;
  }
}

function isGenerationSchedule(run) {
  return run?.event === 'schedule' && run.path === workflowPath;
}

function hasNewerSuccessfulSchedule(gh, repoPath, id, number, attempt) {
  const pages = JSON.parse(gh('api', `${repoPath}/actions/workflows/${workflowFile}/runs`,
    '--method', 'GET', '--paginate', '--slurp', '-f', 'event=schedule',
    '-f', 'status=success', '-F', 'per_page=100'));
  return pages.some(page => page.workflow_runs.some(run =>
    isGenerationSchedule(run) && run.status === 'completed' && run.conclusion === 'success'
    && (run.run_number > number
      || (run.run_number === number && String(run.id) === id && run.run_attempt > attempt))));
}

function reportPrecedesRecovery(report, runBase, currentRun, currentId, getReportedRun) {
  const id = failureRunId(report.body, runBase);
  if (!id) {
    return true;
  }

  const order = report.body.match(/^- Run number: ([1-9]\d*) \(attempt ([1-9]\d*)\)\r?$/m);
  if (order) {
    const number = Number(order[1]);
    const attempt = Number(order[2]);
    return id === currentId
      ? number === currentRun.run_number && attempt < currentRun.run_attempt
      : number < currentRun.run_number;
  }

  // The latest attempt is confirmed successful, so a legacy report for this ID is superseded.
  if (id === currentId) {
    return true;
  }

  const run = getReportedRun(id);
  if (!run) {
    // A deleted run without ordering metadata is safe to clear only if its report
    // was published before the successful run was originally created.
    return Date.parse(report.created_at) < Date.parse(currentRun.created_at);
  }
  return isGenerationSchedule(run) && Number.isSafeInteger(run.run_number)
    && run.run_number < currentRun.run_number;
}

export function syncScheduledAlert(env, gh) {
  if (env.GENERATION_EVENT !== 'schedule') {
    return;
  }

  const results = {
    'Generation safety': env.VALIDATE_RESULT,
    'Tool catalog': env.CATALOG_RESULT,
    'Linux generation': env.LINUX_RESULT,
    'Windows generation': env.WINDOWS_RESULT,
    Publication: env.PUBLICATION_RESULT,
  };
  const failed = Object.values(results).some(result => result === 'failure' || result === 'cancelled');
  const recovered = env.GENERATION_CONCLUSION === 'success';
  if (!failed && !recovered) {
    return;
  }

  const number = Number(env.GENERATION_RUN_NUMBER);
  const attempt = Number(env.GENERATION_RUN_ATTEMPT);
  if (!Number.isSafeInteger(number) || number < 1 || !Number.isSafeInteger(attempt) || attempt < 1) {
    throw new Error('Expected a positive CLI generation run number and attempt.');
  }

  const repoPath = `repos/${env.GH_REPO}`;
  const runBase = `${env.GITHUB_SERVER_URL}/${env.GH_REPO}/actions/runs/`;
  const currentId = env.GENERATION_RUN_ID;
  const runUrl = `${runBase}${currentId}`;
  // Read run history under the alert job's concurrency lock, including when recovery had no alert to close.
  if (failed && hasNewerSuccessfulSchedule(gh, repoPath, currentId, number, attempt)) {
    return;
  }

  const issues = JSON.parse(gh('api', `${repoPath}/issues`, '--method', 'GET', '--paginate', '--slurp',
    '-f', 'state=open', '-f', `creator=${bot}`, '-F', 'per_page=100')).flat();
  const alert = issues.find(issue => issue.title === title && issue.user?.login === bot
    && !issue.pull_request && failureRunId(issue.body, runBase));

  if (failed) {
    const body = [
      failureHeading,
      '',
      `- Run: ${runUrl}`,
      `- Run number: ${number} (attempt ${attempt})`,
      ...Object.entries(results).map(([name, result]) => `- ${name}: ${result}`),
      '',
      'Inspect failed matrix jobs and keep this issue open until a scheduled run succeeds.',
    ].join('\n');
    if (alert) {
      gh('issue', 'comment', String(alert.number), '--body', body);
    } else {
      gh('issue', 'create', '--title', title, '--body', body, '--label', 'bug');
    }
    return;
  }
  if (!alert) {
    return;
  }

  const comments = JSON.parse(gh('api', `${repoPath}/issues/${alert.number}/comments`,
    '--paginate', '--slurp')).flat();
  const currentRun = getRun(gh, repoPath, currentId);
  // Replayed completion events still carry the attempt that originally succeeded.
  if (!isGenerationSchedule(currentRun) || currentRun.run_number !== number
    || currentRun.run_attempt !== attempt || currentRun.status !== 'completed'
    || currentRun.conclusion !== 'success') {
    return;
  }

  const reports = [alert, ...comments.filter(comment => comment.user?.login === bot)];
  const reportedRuns = new Map();
  function getReportedRun(id) {
    if (!reportedRuns.has(id)) {
      reportedRuns.set(id, getRun(gh, repoPath, id));
    }
    return reportedRuns.get(id);
  }
  if (!reports.every(report => reportPrecedesRecovery(report, runBase, currentRun, currentId, getReportedRun))) {
    return;
  }

  gh('issue', 'close', String(alert.number), '--reason', 'completed', '--comment',
    `Scheduled CLI option generation recovered in ${runUrl}.`);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  syncScheduledAlert(process.env, (...args) => execFileSync('gh', args, { encoding: 'utf8' }));
}
