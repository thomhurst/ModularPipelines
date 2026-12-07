import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { ArtifactNotFoundError, DefaultArtifactClient } from '@actions/artifact';
import { ArtifactValidationError } from './artifact-errors.mjs';
import { publishSnapshot, withCoordinatorDiagnostics } from './coordinator-diagnostics.mjs';

export async function exerciseDiagnostics(environment, abrupt, publish, intervalMs = 2_000) {
  const mode = abrupt ? 'abrupt' : 'normal';
  let child;
  let ready;
  let uploaded = 0;
  let latest;
  const timeout = setTimeout(() => child?.kill('SIGKILL'), 75_000);
  try {
    const exit = await withCoordinatorDiagnostics(environment, childEnvironment => {
      child = spawn(process.execPath, ['-e', `
        require('node:fs').writeFileSync(process.argv[1], '4 2');
        process.send('ready');
        process.on('message', () => process.disconnect());
      `, childEnvironment.MODULARPIPELINES_COORDINATOR_PROGRESS], {
        stdio: ['ignore', 'ignore', 'ignore', 'ipc'],
      });
      ready = new Promise(resolve => {
        child.once('message', () => resolve(true));
        child.once('close', () => resolve(false));
      });
      return new Promise((resolve, reject) => {
        child.once('error', reject);
        child.once('exit', (code, signal) => resolve({ code, signal }));
      });
    }, {
      intervalMs,
      prefix: `coordinator-diagnostics-probe-${mode}`,
      async publish(directory, name) {
        if (!await ready || !await publish(directory, name)) return false;
        latest = name;
        if (++uploaded === 2) {
          if (abrupt) child.kill('SIGKILL');
          else child.send('finish');
        }
        return true;
      },
    });
    assert.deepEqual(exit, abrupt ? { code: null, signal: 'SIGKILL' } : { code: 0, signal: null });
    assert.equal(uploaded, 2, 'Expected two completed uploads before the pipeline stopped.');
    return latest;
  } finally {
    clearTimeout(timeout);
    if (child?.exitCode === null && child.signalCode === null) child.kill('SIGKILL');
  }
}

async function downloadSnapshot(client, name, directory) {
  for (let attempt = 0; ; attempt++) {
    try {
      const { artifact } = await client.getArtifact(name);
      const result = await client.downloadArtifact(artifact.id, { path: directory, expectedHash: artifact.digest });
      assert.equal(Boolean(result.digestMismatch), false);
      return JSON.parse(await readFile(path.join(directory, 'coordinator.json'), 'utf8'));
    } catch (error) {
      if (!(error instanceof ArtifactNotFoundError) || attempt >= 6) throw error;
      await delay(1000 * 2 ** attempt);
    }
  }
}

export async function validateCoordinatorDiagnostics(environment = process.env, client = new DefaultArtifactClient()) {
  for (const abrupt of [false, true]) {
    const mode = abrupt ? 'SIGKILL' : 'normal exit';
    let directory;
    try {
      const latest = await exerciseDiagnostics(environment, abrupt, publishSnapshot);
      directory = await mkdtemp(path.join(environment.RUNNER_TEMP, 'diagnostics-download-'));
      const diagnostic = await downloadSnapshot(client, latest, directory);
      assert.deepEqual(diagnostic.progress, { started: 4, ended: 2 });
      assert.ok(diagnostic.memoryKiB.MemTotal > 0);
      assert.ok(diagnostic.memoryKiB.MemAvailable >= 0);
      assert.ok(diagnostic.memoryKiB.SwapTotal >= 0);
      assert.ok(diagnostic.memoryKiB.SwapFree >= 0);
      assert.ok(Number.isFinite(Date.parse(diagnostic.sampledAt)));
      console.log(`Retrieved pre-exit diagnostics for the ${mode} probe.`);
    } catch (error) {
      throw new ArtifactValidationError(`Coordinator diagnostics verification failed for the ${mode} probe.`, { cause: error });
    } finally {
      if (directory) await rm(directory, { recursive: true, force: true });
    }
  }
}
