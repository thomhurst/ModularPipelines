import assert from 'node:assert/strict';
import { mkdtemp, readFile, rename, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { recordsCoordinatorDiagnostics, withCoordinatorDiagnostics } from './coordinator-diagnostics.mjs';
import { snapshot } from './publish-coordinator-diagnostics.mjs';
import { exerciseDiagnostics } from './validate-coordinator-diagnostics.mjs';

async function fixture(t) {
  const directory = await mkdtemp(path.join(os.tmpdir(), 'diagnostics-test-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  return directory;
}

test('only the Linux distributed coordinator records diagnostics', () => {
  const coordinator = {
    RUNNER_OS: 'Linux',
    MODULARPIPELINES_INSTANCE_INDEX: '0',
    MODULARPIPELINES_GITHUB_ARTIFACTS: 'true',
  };
  assert.ok(recordsCoordinatorDiagnostics(coordinator));
  assert.equal(recordsCoordinatorDiagnostics({ ...coordinator, RUNNER_OS: 'macOS' }), false);
  assert.equal(recordsCoordinatorDiagnostics({ ...coordinator, MODULARPIPELINES_INSTANCE_INDEX: '1' }), false);
  assert.equal(recordsCoordinatorDiagnostics({ ...coordinator, MODULARPIPELINES_GITHUB_ARTIFACTS: 'false' }), false);
});

test('snapshots contain only permitted memory fields and bounded counters', async t => {
  const directory = await fixture(t);
  const meminfo = path.join(directory, 'meminfo');
  await writeFile(meminfo, 'MemTotal: 6000 kB\nMemAvailable: 3000 kB\nSwapTotal: 4000 kB\nSwapFree: 1000 kB\nOther: 99 kB\n');
  assert.equal((await snapshot(directory, meminfo)).progress, null);
  const progress = path.join(directory, 'progress');
  await writeFile(progress, '9 7');
  const { memoryKiB, progress: counters } = await snapshot(directory, meminfo);
  assert.deepEqual(memoryKiB, { MemTotal: 6000, MemAvailable: 3000, SwapTotal: 4000, SwapFree: 1000 });
  assert.deepEqual(counters, { started: 9, ended: 7 });
  for (const invalid of ['9 7\nSECRET', '1'.repeat(64), '9']) {
    await writeFile(progress, invalid);
    assert.equal((await snapshot(directory, meminfo)).progress, null);
  }
});

for (const abrupt of [false, true]) {
  test(`retrieves periodic snapshots after ${abrupt ? 'abrupt' : 'normal'} pipeline exit`, async t => {
    const directory = await fixture(t);
    const meminfo = path.join(directory, 'meminfo');
    await writeFile(meminfo, 'MemAvailable: 3000 kB\nSwapFree: 1000 kB\n');
    const latest = await exerciseDiagnostics({
      RUNNER_TEMP: directory, GITHUB_RUN_ID: '1234', GITHUB_RUN_ATTEMPT: '2',
    }, abrupt, async (source, name) => {
      const temporary = path.join(source, 'snapshot.json');
      await writeFile(temporary, JSON.stringify(await snapshot(source, meminfo)));
      await rename(temporary, path.join(directory, name));
      return true;
    }, 30);
    assert.equal(latest, `coordinator-diagnostics-probe-${abrupt ? 'abrupt' : 'normal'}-1234-2-02`);
    const downloaded = JSON.parse(await readFile(path.join(directory, latest), 'utf8'));
    assert.deepEqual(downloaded.progress, { started: 4, ended: 2 });
    assert.deepEqual(downloaded.memoryKiB, { MemAvailable: 3000, SwapFree: 1000 });
  });
}

test('upload failure preserves the pipeline result', async t => {
  const directory = await fixture(t);
  const result = await withCoordinatorDiagnostics({
    RUNNER_TEMP: directory, GITHUB_RUN_ID: '1234', GITHUB_RUN_ATTEMPT: '2',
  }, async () => 5, {
    async publish() { throw new Error('Transfer failed'); },
  });
  assert.equal(result, 5);
});

test('reads the real Linux memory and swap counters', { skip: process.platform !== 'linux' }, async t => {
  const { memoryKiB } = await snapshot(await fixture(t));
  assert.ok(memoryKiB.MemTotal > 0);
  assert.ok(memoryKiB.MemAvailable >= 0);
  assert.ok(memoryKiB.SwapTotal >= 0);
  assert.ok(memoryKiB.SwapFree >= 0);
});
