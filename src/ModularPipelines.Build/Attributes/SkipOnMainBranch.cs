using ModularPipelines;
using ModularPipelines.Attributes;
using ModularPipelines.Context;

namespace ModularPipelines.Build.Attributes;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public class SkipOnMainBranch : RunConditionAttribute
{
    public SkipOnMainBranch()
        : base(ConditionIntent.Skip)
    {
    }

    public override string ConditionNames => nameof(SkipOnMainBranch);

#pragma warning disable SA1315 // Preserve the public parameter name for named-argument callers.
    public override async Task<bool> EvaluateAsync(IPipelineContext pipelineContext, CancellationToken cancellationToken)
#pragma warning restore SA1315
    {
        var repositoryInfo = await pipelineContext.Tools.Git.Information.GetInfoAsync(cancellationToken).ConfigureAwait(false);
        return repositoryInfo?.BranchName == "main";
    }
}
