import { spawn } from 'node:child_process';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { artifactErrorMessage } from './artifact-errors.mjs';
import { recordsCoordinatorDiagnostics, withCoordinatorDiagnostics } from './coordinator-diagnostics.mjs';

// JavaScript actions receive the runtime token needed by @actions/artifact.
// Keep it in this process tree rather than exporting it to subsequent steps.
export function startPipeline(sourceEnvironment, startProcess = spawn) {
  const environment = { ...sourceEnvironment };
  // Preserve the native compiler's GC defaults on macOS.
  if (environment.RUNNER_OS === 'macOS') {
    delete environment.DOTNET_gcServer;
    delete environment.COMPlus_gcServer;
  }
  return startProcess('dotnet', [path.join(environment.RUNNER_TEMP, 'pipeline-host', 'ModularPipelines.Build.dll')], {
    cwd: path.join(environment.GITHUB_WORKSPACE, 'src', 'ModularPipelines.Build'),
    env: environment,
    stdio: 'inherit',
  });
}

// Returns the process exit code; only messages from artifactErrorMessage reach the log.
export async function checkCoordinatorDiagnostics(validate = async () => {
  const { validateCoordinatorDiagnostics } = await import('./validate-coordinator-diagnostics.mjs');
  await validateCoordinatorDiagnostics();
}) {
  try {
    await validate();
    return 0;
  } catch (error) {
    console.error(`Coordinator diagnostics artifact validation failed: ${artifactErrorMessage(error)}`);
    return 1;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  if (process.env.MODULARPIPELINES_COORDINATOR_DIAGNOSTICS_CHECK === 'true') {
    process.exitCode = await checkCoordinatorDiagnostics();
  } else {
    const run = environment => new Promise(resolve => {
      const child = startPipeline(environment);
      const interrupt = () => child.kill('SIGINT');
      const terminate = () => child.kill('SIGTERM');
      process.once('SIGINT', interrupt);
      process.once('SIGTERM', terminate);
      child.once('error', () => console.error('Unable to start the pipeline host.'));
      child.once('close', code => {
        process.off('SIGINT', interrupt);
        process.off('SIGTERM', terminate);
        resolve(code ?? 1);
      });
    });
    process.exitCode = recordsCoordinatorDiagnostics(process.env)
      ? await withCoordinatorDiagnostics(process.env, run)
      : await run(process.env);
  }
}
