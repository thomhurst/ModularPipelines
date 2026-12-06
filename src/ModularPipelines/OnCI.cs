using System.Diagnostics.CodeAnalysis;
using ModularPipelines.Context;

namespace ModularPipelines;

/// <summary>
/// A condition that returns true when running in a CI environment.
/// </summary>
/// <remarks>
/// Uses <see cref="IBuildSystemContext.IsCI"/>.
/// </remarks>
/// <example>
/// <code>
/// [RunIf&lt;OnCI&gt;]
/// public class PublishModule : Module&lt;None&gt;
/// {
///     // Only runs in CI, skipped locally
/// }
/// </code>
/// </example>
[ExcludeFromCodeCoverage]
public sealed class OnCI : IRunCondition, IPlanningSafe
{
    /// <inheritdoc />
    public Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken)
    {
        return Task.FromResult(context.Environment.BuildSystem.IsCI);
    }
}
