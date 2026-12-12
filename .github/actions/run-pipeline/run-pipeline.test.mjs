import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import { ArtifactValidationError, artifactErrorMessage } from './artifact-errors.mjs';
import { checkCoordinatorDiagnostics, startPipeline } from './run-pipeline.mjs';

for (const event of ['push', 'pull_request']) {
  for (const platform of ['Linux', 'Windows', 'macOS']) {
    test(`pipeline environment on ${event}/${platform} retains artifact authentication`, () => {
      const environment = {
        GITHUB_EVENT_NAME: event, RUNNER_OS: platform,
        RUNNER_TEMP: '/runner/temp', GITHUB_WORKSPACE: '/runner/workspace',
        DOTNET_gcServer: '0', COMPlus_gcServer: '0',
        ACTIONS_RUNTIME_TOKEN: 'runtime-token', ACTIONS_RESULTS_URL: 'results-url',
      };
      startPipeline(environment, (command, args, options) => {
        assert.equal(command, 'dotnet');
        assert.deepEqual(args, [path.join(environment.RUNNER_TEMP, 'pipeline-host', 'ModularPipelines.Build.dll')]);
        assert.equal(options.cwd, path.join(environment.GITHUB_WORKSPACE, 'src', 'ModularPipelines.Build'));
        assert.equal(options.env.DOTNET_gcServer, platform === 'macOS' ? undefined : '0');
        assert.equal(options.env.COMPlus_gcServer, platform === 'macOS' ? undefined : '0');
        assert.equal(options.env.ACTIONS_RUNTIME_TOKEN, 'runtime-token');
        assert.equal(options.env.ACTIONS_RESULTS_URL, 'results-url');
        assert.equal(options.stdio, 'inherit');
      });
      assert.equal(environment.DOTNET_gcServer, '0');
    });
  }
}

test('Linux primary instance inherits stdout without a resource sampler', () => {
  const environment = {
    RUNNER_OS: 'Linux', MODULARPIPELINES_INSTANCE_INDEX: '0',
    RUNNER_TEMP: '/runner/temp', GITHUB_WORKSPACE: '/runner/workspace',
  };
  startPipeline(environment, (command, args, options) => {
    assert.equal(options.stdio, 'inherit');
  });
});

test('safe error formatting never prints untrusted SDK messages or causes', () => {
  const secret = 'https://storage.invalid/archive?sig=do-not-log';
  assert.equal(artifactErrorMessage(new Error(secret)), 'GitHub artifact operation failed.');
  assert.equal(artifactErrorMessage(new ArtifactValidationError('Safe stage.', { cause: new Error(secret) })), 'Safe stage.');
});

test('diagnostics check reports only safe failure details and fails the step', async t => {
  const errors = [];
  t.mock.method(console, 'error', message => errors.push(message));
  const secret = 'https://storage.invalid/archive?sig=do-not-log';
  assert.equal(await checkCoordinatorDiagnostics(async () => {
    throw new ArtifactValidationError('Coordinator diagnostics verification failed for the normal exit probe.', { cause: new Error(secret) });
  }), 1);
  assert.equal(await checkCoordinatorDiagnostics(async () => { throw new Error(secret); }), 1);
  assert.deepEqual(errors, [
    'Coordinator diagnostics artifact validation failed: Coordinator diagnostics verification failed for the normal exit probe.',
    'Coordinator diagnostics artifact validation failed: GitHub artifact operation failed.',
  ]);
  assert.equal(await checkCoordinatorDiagnostics(async () => {}), 0);
});
