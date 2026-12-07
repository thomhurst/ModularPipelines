import { spawn } from 'node:child_process';
import { mkdtemp, rm } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const publishScript = fileURLToPath(new URL('./publish-coordinator-diagnostics.mjs', import.meta.url));

export function recordsCoordinatorDiagnostics(environment) {
  return environment.RUNNER_OS === 'Linux' &&
    environment.MODULARPIPELINES_INSTANCE_INDEX === '0' &&
    environment.MODULARPIPELINES_GITHUB_ARTIFACTS === 'true';
}

export function publishSnapshot(directory, name) {
  return new Promise(resolve => {
    // The SDK emits upload logs and can include storage URLs in errors. Keep its
    // streams separate from pipeline logs and bound the entire transfer.
    const uploader = spawn(process.execPath, [publishScript, directory, name], {
      stdio: 'ignore',
      timeout: 25_000,
      killSignal: 'SIGKILL',
    });
    uploader.once('error', () => resolve(false));
    uploader.once('exit', code => resolve(code === 0));
  });
}

export async function withCoordinatorDiagnostics(environment, runPipeline, {
  intervalMs = 120_000, publish = publishSnapshot, prefix = 'coordinator-diagnostics',
} = {}) {
  const { GITHUB_RUN_ID: runId, GITHUB_RUN_ATTEMPT: attempt, RUNNER_TEMP: temp } = environment;
  if (!temp || !/^\d+$/.test(runId ?? '') || !/^\d+$/.test(attempt ?? '')) {
    return runPipeline(environment);
  }

  let directory;
  try {
    directory = await mkdtemp(path.join(temp, 'coordinator-diagnostics-'));
  } catch {
    console.warn('Could not create the coordinator diagnostics directory.');
    return runPipeline(environment);
  }

  let sequence = 0;
  let active;
  let failures = 0;

  function sample() {
    // One immediate sample and at most one every two minutes in a 90-minute job.
    if (active || sequence >= 46) return;
    const name = `${prefix}-${runId}-${attempt}-${String(++sequence).padStart(2, '0')}`;
    active = Promise.resolve()
      .then(() => publish(directory, name))
      .catch(() => false)
      .then(published => {
        if (!published) failures++;
        active = undefined;
      });
  }

  const timer = setInterval(sample, intervalMs);
  try {
    const pipeline = runPipeline({
      ...environment,
      MODULARPIPELINES_COORDINATOR_PROGRESS: path.join(directory, 'progress'),
    });
    sample();
    return await pipeline;
  } finally {
    clearInterval(timer);
    // Let an upload that started during the run finish. No post-run sample.
    await active;
    await rm(directory, { recursive: true, force: true }).catch(() => {});
    if (failures) console.warn(`Coordinator diagnostics missed ${failures} upload(s).`);
  }
}
