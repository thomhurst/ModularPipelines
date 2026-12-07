import assert from 'node:assert/strict';
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { preparePowerShellCache, protectPowerShellEnvironment, protectPowerShellStartup, verifyPowerShell } from './powershell-cache.mjs';

test('each job gets empty, read-only startup profiles without reusing a poisoned cache', t => {
  const root = mkdtempSync(path.join(os.tmpdir(), 'powershell-cache-test-'));
  const profiles = [];
  t.after(() => {
    // Windows requires clearing read-only before removing the test files.
    for (const profile of profiles) chmodSync(profile, 0o600);
    rmSync(root, { recursive: true, force: true });
  });
  const existingCache = path.join(root, 'powershell');
  mkdirSync(existingCache);
  const poisonedProfile = path.join(existingCache, 'StartupProfileData-NonInteractive');
  writeFileSync(poisonedProfile, 'corrupted profile');

  const first = preparePowerShellCache(root);
  const second = preparePowerShellCache(root);
  assert.notEqual(first, second);
  for (const cacheHome of [first, second]) {
    assert.equal(path.dirname(cacheHome), root);
    for (const mode of ['Interactive', 'NonInteractive']) {
      const profile = path.join(cacheHome, 'powershell', `StartupProfileData-${mode}`);
      profiles.push(profile);
      assert.equal(readFileSync(profile).length, 0);
      assert.equal(statSync(profile).mode & 0o222, 0);
    }
  }
  assert.equal(readFileSync(poisonedProfile, 'utf8'), 'corrupted profile');
});

test('startup probes overlap and inherit the protected cache', { timeout: 5000 }, async () => {
  const inherited = { PATH: '/tools', DOTNET_MultiCoreJitMinNumCpus: '2', DOTNET_ReadyToRun: '1' };
  const environment = protectPowerShellEnvironment(inherited, '/protected/cache');
  assert.equal(environment.XDG_CACHE_HOME, '/protected/cache');
  assert.equal(environment.DOTNET_MultiCoreJitMinNumCpus, 'FFFFFFFF');
  assert.equal(environment.DOTNET_ReadyToRun, '0');
  assert.equal(inherited.DOTNET_ReadyToRun, '1');
  assert.equal(environment.PATH, '/tools');
  assert.equal(inherited.DOTNET_MultiCoreJitMinNumCpus, '2');
  let started = 0;
  let release;
  const ready = new Promise(resolve => { release = resolve; });
  const results = await verifyPowerShell(environment, async (tool, args, options) => {
    assert.equal(tool, 'pwsh');
    assert.deepEqual(args.slice(0, 4), ['-NoLogo', '-NoProfile', '-NonInteractive', '-Command']);
    assert.match(args[4], /System.Runtime.Numerics/);
    assert.equal(options.env, environment);
    assert.equal(options.timeout, 30_000);
    if (++started === 4) release();
    await ready;
    return { stdout: 'assembly\nversion\nPOWERSHELL_STARTUP_OK\n' };
  });
  assert.equal(results.length, 4);
});

test('a PowerShell startup abort reports the exit code and captured stderr', async t => {
  const log = t.mock.method(console, 'error', () => {});
  const abort = Object.assign(new Error('PowerShell aborted'), { code: 134, stderr: 'startup error\n' });
  await assert.rejects(verifyPowerShell({}, async () => { throw abort; }), error => error === abort);
  assert.match(log.mock.calls[0].arguments[0], /probe 1 failed \(134\): PowerShell aborted\nstartup error/i);
});

test('a startup abort logs runtime identity from a successful sibling before failing', async t => {
  const log = t.mock.method(console, 'error', () => {});
  const abort = Object.assign(new Error('PowerShell aborted'), { signal: 'SIGSEGV' });
  const psHome = '/opt/microsoft/powershell/7';
  const psVersion = '7.6.0';
  const dotnetVersion = '10.0.0';
  let started = 0;
  let completed = 0;

  await assert.rejects(verifyPowerShell({}, async () => {
    if (++started === 1) throw abort;
    await new Promise(resolve => setImmediate(resolve));
    completed++;
    return { stdout: [psHome, psVersion, dotnetVersion, 'POWERSHELL_STARTUP_OK'].join('\n') };
  }), error => error === abort);

  assert.equal(started, 4);
  assert.equal(completed, 3);
  assert.equal(log.mock.callCount(), 4);
  assert.match(log.mock.calls[0].arguments[0], /probe 1 failed.*SIGSEGV/i);
  const siblingOutput = log.mock.calls[1].arguments[0];
  assert.match(siblingOutput, /probe 2 succeeded/i);
  assert.ok(siblingOutput.includes([psHome, psVersion, dotnetVersion].join('\n')));
});

test('a missing completion marker fails validation even on exit zero', async t => {
  const log = t.mock.method(console, 'error', () => {});
  await assert.rejects(verifyPowerShell({}, async () => ({ stdout: 'incomplete startup\n' })), /did not complete/);
  assert.match(log.mock.calls[0].arguments[0], /probe 1 failed: PowerShell startup probe did not complete\.\nincomplete startup/i);
});

test('later job steps receive the exact runtime protection used by every probe', async t => {
  const root = mkdtempSync(path.join(os.tmpdir(), 'powershell-export-test-'));
  t.after(() => {
    // Clear the read-only profiles before cleanup on Windows.
    for (const mode of ['Interactive', 'NonInteractive']) {
      chmodSync(path.join(cacheHome, 'powershell', `StartupProfileData-${mode}`), 0o600);
    }
    rmSync(root, { recursive: true, force: true });
  });
  const githubEnv = path.join(root, 'github-env');
  writeFileSync(githubEnv, 'EXISTING=value\n');
  let cacheHome;
  let probes = 0;
  await protectPowerShellStartup({ RUNNER_TEMP: root, GITHUB_ENV: githubEnv, PATH: '/tools' }, async (_tool, _args, options) => {
    cacheHome = options.env.XDG_CACHE_HOME;
    assert.equal(options.env.DOTNET_MultiCoreJitMinNumCpus, 'FFFFFFFF');
    assert.equal(options.env.DOTNET_ReadyToRun, '0');
    probes++;
    return { stdout: 'POWERSHELL_STARTUP_OK\n' };
  });
  assert.equal(probes, 4);
  assert.equal(readFileSync(githubEnv, 'utf8'),
    `EXISTING=value\nXDG_CACHE_HOME=${cacheHome}\nDOTNET_MultiCoreJitMinNumCpus=FFFFFFFF\nDOTNET_ReadyToRun=0\n`);
});

test('crash report collection receives failed probe PIDs and preserves the original failure', async t => {
  const log = t.mock.method(console, 'error', () => {});
  const abort = Object.assign(new Error('PowerShell aborted'), { signal: 'SIGSEGV' });
  let started = 0;
  await assert.rejects(verifyPowerShell({}, () => {
    const pid = ++started;
    const probe = pid === 2 || pid === 4
      ? Promise.reject(abort)
      : Promise.resolve({ stdout: 'POWERSHELL_STARTUP_OK\n' });
    return Object.assign(probe, { child: { pid } });
  }, async (pids, startedAt) => {
    assert.deepEqual([...pids].sort(), [2, 4]);
    assert.ok(startedAt <= Date.now());
    throw new Error('report directory unavailable');
  }), error => error === abort);
  assert.equal(log.mock.callCount(), 5);
  assert.match(log.mock.calls[4].arguments[0], /report directory unavailable/);
});
