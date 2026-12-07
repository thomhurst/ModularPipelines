import { execFile } from 'node:child_process';
import { appendFileSync, chmodSync, mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { pathToFileURL } from 'node:url';
import { collectPowerShellCrashReports } from './powershell-crash-reports.mjs';

export function preparePowerShellCache(runnerTemp) {
  const cacheHome = mkdtempSync(path.join(runnerTemp, 'powershell-cache-'));
  const cache = path.join(cacheHome, 'powershell');
  mkdirSync(cache);
  // Parallel pwsh sessions can corrupt their shared multicore-JIT startup profile.
  // -NoProfile does not disable it. Use fresh, read-only files, as documented in
  // https://github.com/PowerShell/PowerShell/issues/26528 (dotnet/runtime#121977).
  for (const mode of ['Interactive', 'NonInteractive']) {
    const profile = path.join(cache, `StartupProfileData-${mode}`);
    writeFileSync(profile, '', { flag: 'wx', mode: 0o444 });
    chmodSync(profile, 0o444);
  }
  return cacheHome;
}

export function protectPowerShellEnvironment(environment, cacheHome) {
  return {
    ...environment,
    XDG_CACHE_HOME: cacheHome,
    // CoreCLR enables ProfileOptimization only when the CPU count reaches this
    // threshold. DWORD environment settings use hexadecimal: FFFFFFFF disables
    // both playback and gathering on hosted runners, unlike file permissions.
    // https://github.com/dotnet/runtime/blob/v10.0.0/src/coreclr/vm/multicorejit.cpp
    DOTNET_MultiCoreJitMinNumCpus: 'FFFFFFFF',
    // Hosted macOS still segfaults before the first command with profiling off
    // (#7502). Bypass the ReadyToRun loader path as well; upstream stress tests
    // report no crashes with this setting, at the cost of more startup JIT work.
    // https://github.com/PowerShell/PowerShell/issues/26528#issuecomment-6777944180
    DOTNET_ReadyToRun: '0',
  };
}

export async function verifyPowerShell(environment, run = promisify(execFile), collectReports) {
  // Exercise the same non-interactive startup as command and installer fixtures,
  // including the assembly whose corrupted name caused #7200. Fail on any abort.
  const command = "$ErrorActionPreference = 'Stop'; "
    + "[System.Reflection.Assembly]::Load('System.Runtime.Numerics').FullName; "
    + "$PSHOME; $PSVersionTable.PSVersion.ToString(); [Environment]::Version.ToString(); "
    + "Write-Output 'POWERSHELL_STARTUP_OK'";
  const startedAt = Date.now();
  const probePids = [];
  const outcomes = await Promise.allSettled(Array.from({ length: 4 }, async (_, index) => {
    const probe = run('pwsh', ['-NoLogo', '-NoProfile', '-NonInteractive', '-Command', command], {
      env: environment,
      timeout: 30_000,
      maxBuffer: 64 * 1024,
    });
    probePids[index] = probe.child?.pid;
    const { stdout, stderr } = await probe;
    if (!stdout.split(/\r?\n/).includes('POWERSHELL_STARTUP_OK')) {
      throw Object.assign(new Error('PowerShell startup probe did not complete.'), { stdout, stderr });
    }
    return stdout;
  }));
  const failure = outcomes.find(outcome => outcome.status === 'rejected');
  if (failure) {
    const failedPids = new Set();
    for (const [index, outcome] of outcomes.entries()) {
      const probe = `PowerShell startup probe ${index + 1}`;
      if (outcome.status === 'fulfilled') {
        console.error(`${probe} succeeded:\n${outcome.value.trimEnd()}`);
        continue;
      }

      const error = outcome.reason;
      if (probePids[index] !== undefined) failedPids.add(probePids[index]);
      const status = error?.signal ?? error?.code;
      const suffix = status == null ? '' : ` (${status})`;
      console.error([
        `${probe} failed${suffix}: ${error?.message ?? String(error)}`,
        error?.stdout?.trimEnd(),
        error?.stderr?.trimEnd(),
      ].filter(Boolean).join('\n'));
    }
    if (collectReports && failedPids.size > 0) {
      try {
        await collectReports(failedPids, startedAt);
      } catch (error) {
        console.error(`Could not collect PowerShell crash reports: ${error.message}`);
      }
    }
    throw failure.reason;
  }
  return outcomes.map(outcome => outcome.value);
}

export async function protectPowerShellStartup(inherited, run, collectReports) {
  const cacheHome = preparePowerShellCache(inherited.RUNNER_TEMP);
  const environment = protectPowerShellEnvironment(inherited, cacheHome);
  const results = await verifyPowerShell(environment, run, collectReports);
  // Export the same protection to the worker and the fixture processes it starts.
  appendFileSync(inherited.GITHUB_ENV,
    `XDG_CACHE_HOME=${cacheHome}\nDOTNET_MultiCoreJitMinNumCpus=${environment.DOTNET_MultiCoreJitMinNumCpus}\nDOTNET_ReadyToRun=${environment.DOTNET_ReadyToRun}\n`);
  return results;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    const collectReports = process.platform === 'darwin' ? async (pids, startedAt) => {
      const saved = await collectPowerShellCrashReports({
        directories: [path.join(homedir(), 'Library/Logs/DiagnosticReports'), '/Library/Logs/DiagnosticReports'],
        output: path.join(process.env.RUNNER_TEMP, 'powershell-startup-crash-reports'),
        pids,
        startedAt,
      });
      console.error(`Collected ${saved} macOS PowerShell crash report(s).`);
    } : undefined;
    const results = await protectPowerShellStartup(process.env, undefined, collectReports);
    console.log(results[0]);
  } catch (error) {
    // Let stderr drain when the runner captures it through a pipe.
    console.error(error);
    process.exitCode = 1;
  }
}
