using System.Text.Json.Serialization;

namespace ModularPipelines.Reporting;

/// <summary>
/// Identifies a monitored machine resource.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ResourceKind>))]
public enum ResourceKind
{
    /// <summary>
    /// Machine-wide CPU.
    /// </summary>
    Cpu,

    /// <summary>
    /// Physical memory usage, which on Linux can be relative to a cgroup v2 limit.
    /// See the <see cref="ResourceUsage"/> remarks.
    /// </summary>
    Memory,
}
