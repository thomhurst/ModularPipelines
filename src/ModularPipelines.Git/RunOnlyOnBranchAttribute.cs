using System.Diagnostics.CodeAnalysis;
using ModularPipelines.Context;

namespace ModularPipelines.Git;

/// <summary>
/// Requires a module to run on the specified branch.
/// </summary>
/// <remarks>
/// Each instance is an independent AND requirement, including alongside grouped RunIfBranch and RunIfBranchStartsWith alternatives.
/// </remarks>
[ExcludeFromCodeCoverage]
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public class RunOnlyOnBranchAttribute(string branchName) : RunConditionAttribute(ConditionIntent.Run)
{
    public override string ConditionNames => $"{nameof(RunOnlyOnBranchAttribute)}({BranchName})";

    public string BranchName { get; } = branchName;

#pragma warning disable SA1315 // Preserve the public parameter name for named-argument callers.
    public override Task<bool> EvaluateAsync(IPipelineContext pipelineContext, CancellationToken cancellationToken)
#pragma warning restore SA1315
    {
        return BranchConditionHelper.CheckBranchMatches(
            pipelineContext,
            BranchName,
            skip: false,
            cancellationToken);
    }
}
