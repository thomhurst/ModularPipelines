using System.Diagnostics.CodeAnalysis;
using ModularPipelines.Context;

namespace ModularPipelines;

/// <summary>
/// A condition that returns true when running locally (not in CI).
/// </summary>
/// <remarks>
/// The inverse of <see cref="OnCI"/>. See <see cref="IBuildSystemContext.IsCI"/>.
/// </remarks>
/// <example>
/// <code>
/// [RunIf&lt;OnLocal&gt;]
/// public class LocalDevModule : Module&lt;None&gt;
/// {
///     // Only runs locally, skipped in CI
/// }
/// </code>
/// </example>
[ExcludeFromCodeCoverage]
public sealed class OnLocal : IRunCondition, IPlanningSafe
{
    /// <inheritdoc />
    public Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken)
    {
        return Task.FromResult(context.Environment.BuildSystem.IsLocal);
    }
}
