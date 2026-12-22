using ModularPipelines;

namespace ModularPipelines.DocumentationSnippets.Caching;

// docs/docs/how-to/module-caching.md: Enable a local cache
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

// docs/docs/how-to/module-caching.md: Share inputs between modules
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

    protected override Task ExecuteAsync(
        IModuleContext context,
        CancellationToken cancellationToken)
    {
        // Check the Markdown files here.
        return Task.CompletedTask;
    }
}
