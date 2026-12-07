import { execFileSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';

const bot = 'github-actions[bot]';
const title = 'Generate CLI Options scheduled run failed';
const failureHeading = 'Scheduled CLI option generation failed.';
const workflowPath = '.github/workflows/generate-cli-options.yml';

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

  const repoPath = `repos/${env.GH_REPO}`;
  const runBase = `${env.GITHUB_SERVER_URL}/${env.GH_REPO}/actions/runs/`;
  const runUrl = `${runBase}${env.GENERATION_RUN_ID}`;
  const issues = JSON.parse(gh('api', `${repoPath}/issues`, '--method', 'GET', '--paginate', '--slurp',
    '-f', 'state=open', '-f', `creator=${bot}`, '-F', 'per_page=100')).flat();
  const alert = issues.find(issue => issue.title === title && issue.user?.login === bot
    && !issue.pull_request && failureRunId(issue.body, runBase));

  if (failed) {
    const body = [
      failureHeading,
      '',
      `- Run: ${runUrl}`,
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
  const reportedRuns = new Set([
    failureRunId(alert.body, runBase),
    ...comments.filter(comment => comment.user?.login === bot)
      .map(comment => failureRunId(comment.body, runBase)).filter(Boolean),
  ]);
  const currentRunNumber = Number(env.GENERATION_RUN_NUMBER);
  for (const id of reportedRuns) {
    // A successful rerun supersedes earlier attempts of the same scheduled run.
    if (id === env.GENERATION_RUN_ID) {
      continue;
    }
    const run = JSON.parse(gh('api', `${repoPath}/actions/runs/${id}`));
    if (run.event !== 'schedule' || run.path !== workflowPath
      || !Number.isSafeInteger(run.run_number) || !(run.run_number < currentRunNumber)) {
      return;
    }
  }

  gh('issue', 'close', String(alert.number), '--reason', 'completed', '--comment',
    `Scheduled CLI option generation recovered in ${runUrl}.`);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  syncScheduledAlert(process.env, (...args) => execFileSync('gh', args, { encoding: 'utf8' }));
}
