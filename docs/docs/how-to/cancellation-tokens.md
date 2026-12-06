---
title: Cancellation Tokens
---

# Cancellation Tokens

When you override a Module's `ExecuteAsync` method, you are provided a `CancellationToken` by the framework.

Pass this token to cancellable operations and check it periodically in long-running loops so your module can stop cooperatively.

In the default [`FailFast` mode](./pipeline-modes.md), a module failure that remains after any applicable retries and failure handling requests cancellation of ordinary modules' execution tokens. In `ContinueOnFailure` mode, the pipeline records the failure and lets independent modules finish.

Cleanup modules configured with [`WithAlwaysRun()`](./always-run.md) are protected from fail-fast cancellation. Their own cancellation rules, such as a configured module timeout, still apply.

## Example

```csharp
public class MyModule : Module<FilePath>
{
    protected override async Task<FilePath> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        return await context.Network.Downloader.DownloadFileAsync(new DownloadFileOptions(new Uri("https://www.example.com/somefile.zip")), cancellationToken);
    }
}
```
