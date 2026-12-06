[assembly: TUnit.Core.ParallelLimiter<ModularPipelines.TestHelpers.PipelineTestParallelLimit>]

namespace ModularPipelines.TestHelpers;

// Start with two concurrent tests to bound cold pipeline startup. Let TUnit
// increase concurrency when its measurements show spare capacity and a speedup.
#pragma warning disable TUNITEXP001 // This limiter is under evaluation in #7633.
public sealed class PipelineTestParallelLimit : TUnit.Core.Interfaces.IAdaptiveParallelLimit
{
    public int Limit => 2;

    public int MinimumLimit => 2;

    public int MaximumLimit => 8;
}
#pragma warning restore TUNITEXP001
