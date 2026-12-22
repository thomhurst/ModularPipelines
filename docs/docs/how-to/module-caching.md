---
title: Cache Module Results
---

# Cache Module Results

Fingerprint-based module caching skips work when its declared inputs have not changed. A cache entry contains the typed module result and files declared with `ProducesArtifact`, so a hit can restore outputs before dependent modules start.

## Enable a local cache

Register the filesystem backend once:

```csharp
using ModularPipelines;
using ModularPipelines.Caching;

builder.AddModuleCache<FileSystemModuleCache>();
```

A custom backend implements `IModuleCacheStore`: `OpenReadAsync`, `WriteAsync`, and `DeleteAsync`
(deleting a missing entry does nothing). `ExistsAsync` defaults to opening and disposing the entry;
override it when the store can check existence more cheaply.

Then declare every file input that can affect a module:

```csharp
[CacheInputs("src/**/*.cs", "*.csproj")]
[ProducesArtifact("application", "artifacts/publish/**/*")]
public sealed class BuildModule : Module<BuildOutput>
{
    protected override Task<BuildOutput> ExecuteAsync(
        IModuleContext context,
        CancellationToken cancellationToken)
    {
        // Build the application here, then return its output location.
        return Task.FromResult(new BuildOutput("artifacts/publish"));
    }
}

public sealed record BuildOutput(string OutputPath);
```

Patterns are relative to `ModuleCacheOptions.WorkingDirectory`. They support `*`, `?`, and recursive `**` wildcards.
A wildcard pattern scans only the directory before its first wildcard: `src/**/*.cs` does not open directories beside `src`.

### Exclude files and directories

Prefix a pattern with `!` to exclude paths from a broad glob:

```csharp
[CacheInputs("**/*.cs", "**/*.csproj", "!**/node_modules/**", "!**/bin/**", "!**/obj/**", "!artifacts/**")]
```

- Exclusions always win, regardless of the order in which patterns are declared.
- A pattern ending in `/**` or `/` skips the whole directory without opening it, so another module can safely recreate
  that directory at the same time. A path without wildcards, such as `!artifacts`, does the same.
- Any other exclusion glob matches files only: `!**/*.g.cs` excludes generated files, but `!**/bin` does not
  exclude the contents of `bin` directories. Use `!**/bin/**`.
- Declare at least one pattern without `!`. Otherwise the fingerprint fails and the module runs uncached.
- To include a file whose name starts with `!`, write `./!name`.

Changing an exclusion pattern invalidates the module's existing cache entries.

### Share inputs between modules

Use `WithCacheInputs` to compute patterns, or to share one list between modules:

```csharp
public static class CacheInputSets
{
    public static readonly string[] Ignored =
        ["!**/node_modules/**", "!**/bin/**", "!**/obj/**", "!artifacts/**"];
}

public sealed class CheckMarkdownModule : Module
{
    protected override void Configure(ModuleConfigurationBuilder module) => module
        .WithCacheInputs("**/*.md")
        .WithCacheInputs(CacheInputSets.Ignored);

    // Check the Markdown files in ExecuteAsync.
}
```

Patterns from `WithCacheInputs` and `[CacheInputs]` combine, and exclusions from either apply to all of them.

The fingerprint contains:

- the module type and its assembly module version ID (MVID), unless explicitly overridden;
- build fingerprints for generic arguments throughout the module's inheritance chain;
- the content and relative path of every declared input;
- explicit key parts and declared environment variable values;
- normalized results from all direct, selector-based, and dynamic dependencies.

A history hit has `ModuleStatus.RestoredFromHistory`; a fingerprint-cache hit has
`ModuleStatus.RestoredFromCache`.

If a recoverable cache read error occurs, the pipeline logs it and runs the module normally.
Cancellation requested through the module execution token during the read still propagates.
If a recoverable cache write error occurs after execution, the pipeline logs it and keeps the
completed module result without rerunning the module.

Use `--no-cache` to bypass all module cache reads and writes for one command-line run. For programmatic control, set `PipelineOptions.DisableModuleCache` to `true`.

## Include configuration

File contents do not represent every input. Add configuration or tool versions explicitly:

```csharp
protected override void Configure(ModuleConfigurationBuilder module) => module
    .WithCacheKeyPart($"configuration={configurationName}")
    .WithCacheKeyPart($"sdk={sdkVersion}")
    .WithCacheEnvironmentVariable("TARGET_RUNTIME");
```

Changing any key part or declared environment value invalidates the entry.

## Stabilize the module version key

By default, the fingerprint includes the module assembly's MVID so rebuilding changed module
code invalidates cached results. Some versioning tools generate different assembly metadata for
every commit, which can also change the MVID when the module implementation is unchanged. This
can eliminate cross-commit cache hits, and changing any code in the assembly can invalidate every
cached module declared by that assembly.

Use an explicit version key only when your build changes the MVID independently of module behavior:

```csharp
protected override void Configure(ModuleConfigurationBuilder module) => module
    .WithCacheKeyPart("configuration=v1")
    .WithCacheAssemblyVersionKey("build-module-v3");
```

You must update this key whenever the module implementation changes. Reusing it after a behavior
change can restore stale results or artifacts. This key only replaces the module assembly's MVID;
generic argument builds still invalidate cached results, including arguments declared on base classes.
Cache misses log bounded fingerprint-component
diagnostics at `Debug`; user-controlled key parts, environment values, exception messages, and
skip reasons appear only as SHA-256 hashes.

## Configure limits and locations

```csharp
builder.AddModuleCache<FileSystemModuleCache>(options => options with
{
    WorkingDirectory = repositoryRoot,
    CacheDirectory = Path.Combine(repositoryRoot, ".cache", "modules"),
    MaxInputFiles = 50_000,
    MaxHashConcurrency = 8,
});
```

`ModuleCacheOptions` is immutable, like `PipelineOptions`: the configuration returns updated options, and
configurations from repeated calls apply in call order. Calling `AddModuleCache` again replaces the store.

The file limit prevents unexpectedly broad globs. Input files are content-hashed concurrently on
every fingerprint calculation, up to `MaxHashConcurrency` files at a time.

## Transfer artifacts between modules

Declare a produced file and consume it through a required dependency:

```csharp
[ProducesArtifact("application", "artifacts/publish.zip")]
public sealed class BuildModule : Module
{
    // Create artifacts/publish.zip.
}

[DependsOn<BuildModule>]
[ConsumesArtifact(typeof(BuildModule), "application", RestorePath = "deploy")]
public sealed class DeployModule : Module
{
    // Read deploy/application.
}
```

Artifact transfer works for standalone and distributed pipelines. Validation requires the producer to be registered, the artifact name to match exactly, and the consumer to reach the producer through required dependencies. An optional dependency cannot guarantee that an artifact exists.

Relative produce and restore paths use `ModuleCacheOptions.WorkingDirectory`. Standalone execution uploads only artifacts needed by runnable consumers, and fails the consumer before execution when a required artifact is missing.

## Share entries through S3 or Redis

The `ModularPipelines.Distributed.Artifacts.S3` and `ModularPipelines.Distributed.Redis` packages provide cross-run cache backends; import the namespace of the same name. Their cache namespaces do not use distributed pipeline run identifiers, so concurrent runs can safely share entries.

```csharp
builder.AddS3ModuleCache(options => options with
{
    BucketName = "pipeline-artifacts",
    Region = "eu-west-2",
});
```

Or use Redis:

```csharp
builder.AddRedisModuleCache(redis => redis with
{
    ConnectionString = "localhost:6379",
    TimeToLive = TimeSpan.FromDays(1),
});
```

Each cache backend takes its own storage options (`S3StorageOptions` or `RedisOptions`). `ModuleCacheOptions` is
immutable, so shared cache settings such as `MaxCacheEntryBytes` are passed as an optional transform:

```csharp
builder.AddRedisModuleCache(
    redis => redis with { ConnectionString = "localhost:6379" },
    cache => cache with { MaxCacheEntryBytes = 2L * 1024 * 1024 * 1024 });
```

The Redis cache keys every entry with the fingerprint as a Redis Cluster hash tag, so it works against clustered
Redis. Large S3 cache entries are uploaded with multipart uploads, so they are not limited to 5 GB.

## Correctness rules

- Declare all file inputs. An undeclared input cannot invalidate a cache entry.
- Add key parts for arguments, configuration objects, external service versions, and other non-file inputs.
- Return dependency values that change whenever relevant upstream state changes. Only direct dependency results are fingerprinted, so constant results or no-value results (`None`, used by non-generic `Module`) do not propagate transitive invalidation.
- Declare environment variables individually; the framework does not fingerprint the entire process environment.
- Input files are content-hashed on every fingerprint calculation. File size and timestamps are not treated as proof that content is unchanged.
- Use `ProducesArtifact` for files a cache hit must recreate.
- Do not cache modules whose result cannot be serialized to JSON.

## V4 option names

The six cache limit properties now use the `Max` prefix consistently. Update object
initializers, `with` expressions, and any serialized configuration keys as follows:

| Previous name | V4 name |
| --- | --- |
| `MaximumInputFiles` | `MaxInputFiles` |
| `MaximumArtifactEntries` | `MaxArtifactEntries` |
| `MaximumArtifactBytes` | `MaxArtifactBytes` |
| `MaximumCacheEntryBytes` | `MaxCacheEntryBytes` |
| `MaximumResultBytes` | `MaxResultBytes` |
| `MaximumHashConcurrency` | `MaxHashConcurrency` |

Defaults, validation, and limit enforcement are unchanged. The renamed options apply
to local, Redis, and S3 module caches.
Structured log properties for these limits also use the new names. Update log
queries that reference the previous `Maximum*` property names.
