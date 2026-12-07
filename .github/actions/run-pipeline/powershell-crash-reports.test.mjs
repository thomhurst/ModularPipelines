import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { collectPowerShellCrashReports } from './powershell-crash-reports.mjs';

test('collects only macOS crash reports for the failed probes, including delayed reports', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'powershell-crash-reports-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const userReports = path.join(root, 'user');
  const systemReports = path.join(root, 'system');
  const output = path.join(root, 'output');
  await mkdir(userReports);
  await mkdir(systemReports);

  const startedAt = Math.floor(Date.now() / 1000) * 1000;
  const launchTime = milliseconds => new Date(milliseconds).toISOString().replace('T', ' ').replace('Z', '0 +0000');
  const report = (fields = {}, bugType = '309') =>
    JSON.stringify({ bug_type: bugType, name: 'pwsh' }) + '\n' + JSON.stringify({
      pid: 123,
      parentPid: process.pid,
      procName: 'pwsh',
      procLaunch: launchTime(startedAt + 100),
      ...fields,
    }, null, 2);
  const first = report();
  const second = report({ pid: 456 });
  await writeFile(path.join(userReports, 'pwsh-current.ips'), first);
  await writeFile(path.join(userReports, 'pwsh-old.ips'), report({ procLaunch: launchTime(startedAt - 1) }));
  await writeFile(path.join(userReports, 'pwsh-other-pid.ips'), report({ pid: 789 }));
  await writeFile(path.join(userReports, 'pwsh-other-parent.ips'), report({ parentPid: process.pid + 1 }));
  await writeFile(path.join(userReports, 'pwsh-other-process.ips'), report({ procName: 'node' }));
  await writeFile(path.join(userReports, 'pwsh-stackshot.ips'), report({}, '288'));
  await writeFile(path.join(userReports, 'pwsh-partial.ips'), '{"bug_type":"309"}\n{');
  await mkdir(path.join(userReports, 'pwsh-directory.ips'));

  const saved = await collectPowerShellCrashReports({
    directories: [path.join(root, 'missing'), userReports, systemReports],
    output,
    pids: new Set([123, 456]),
    startedAt,
    wait: async () => writeFile(path.join(systemReports, 'pwsh-current.ips'), second),
  });

  assert.equal(saved, 2);
  assert.deepEqual((await readdir(output)).sort(), ['123-pwsh-current.ips', '456-pwsh-current.ips']);
  assert.equal(await readFile(path.join(output, '123-pwsh-current.ips'), 'utf8'), first);
  assert.equal(await readFile(path.join(output, '456-pwsh-current.ips'), 'utf8'), second);
});

test('stops waiting when macOS never supplies a matching report', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'powershell-crash-reports-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  let waits = 0;
  const output = path.join(root, 'output');
  const saved = await collectPowerShellCrashReports({
    directories: [root],
    output,
    pids: new Set([123]),
    startedAt: Date.now(),
    wait: async () => { waits++; },
  });

  assert.equal(saved, 0);
  assert.equal(waits, 5);
  assert.deepEqual(await readdir(root), []);
});
