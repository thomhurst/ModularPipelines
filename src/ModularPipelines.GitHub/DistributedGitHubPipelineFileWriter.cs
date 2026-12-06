using System.Reflection;
using ModularPipelines.Attributes;
using ModularPipelines.Context;
using ModularPipelines.Distributed;
using ModularPipelines.Interfaces;
using ModularPipelines.Modules;
using YamlDotNet.Serialization.NamingConventions;

namespace ModularPipelines.GitHub;

internal sealed class DistributedGitHubPipelineFileWriter : IBuildSystemPipelineFileWriter
{
    private const string ValidateRetryScopeCommand = """
        if [ "${{ needs.initialize.outputs.run-identifier }}" != "${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}" ]; then
          echo "::error::Distributed workflows require 'Re-run all jobs'; partial retries cannot recreate the worker matrix."
          exit 1
        fi
        """;

    // Ordered by preference; the matrix provisions runners in this order.
    // Beyond this many distinct planning-safe conditions in one connected set of condition groups, runner
    // planning validates only the requirement every outcome shares.
    private const int MaximumEnumeratedConditions = 12;
    private const string UnrestrictedKey = "*";

    private static readonly (Capability OperatingSystem, string Runner)[] Runners =
    [
        (Capability.Linux, "ubuntu-latest"),
        (Capability.Windows, "windows-latest"),
        (Capability.MacOS, "macos-latest"),
    ];

    private readonly DistributedWorkflowOptions _options;
    private readonly IReadOnlyList<IModule> _modules;

    internal DistributedGitHubPipelineFileWriter(
        DistributedWorkflowOptions options,
        IEnumerable<IModule> modules)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(modules);

        _options = options;
        _modules = [.. modules];
    }

    public async Task WriteAsync(IPipelineContext pipelineHookContext)
    {
        ValidateOptions();

        var redisSecretExpression = GitHubPipelineFileWriter.GetSecretExpression(
            _options.RedisSecretName,
            nameof(DistributedWorkflowOptions.RedisSecretName));
        var matrix = BuildMatrix();
        var environmentVariables = new Dictionary<string, string>(
            _options.EnvironmentVariables ?? new Dictionary<string, string>(),
            StringComparer.Ordinal)
        {
            ["MODULARPIPELINES_INSTANCE_INDEX"] = "${{ matrix.instance }}",
            ["MODULARPIPELINES_TOTAL_INSTANCES"] = matrix.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["REDIS_URL"] = redisSecretExpression,
            ["MODULARPIPELINES_RUN_ID"] = "${{ needs.initialize.outputs.run-identifier }}",
        };

        var yaml = pipelineHookContext.Data.Yaml.ToYaml(new
        {
            _options.Name,
            On = _options.TriggerCondition,
            Jobs = new
            {
                Initialize = new
                {
                    RunsOn = "ubuntu-latest",
                    Outputs = new Dictionary<string, string>
                    {
                        ["run-identifier"] = "${{ steps.identifier.outputs.value }}",
                    },
                    Steps = new object?[]
                    {
                        new
                        {
                            Name = "Initialize coordination",
                            Id = "identifier",
                            Shell = "bash",
                            Run = "echo \"value=${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}\" >> \"$GITHUB_OUTPUT\"",
                        },
                        CheckoutStep(),
                        SetupDotNetStep(),
                        CacheNuGetStep(),
                        new
                        {
                            Name = "Publish portable pipeline host",
                            Shell = "bash",
                            Run = $"dotnet publish {QuotedProjectPath} -c Release{FrameworkArgument} --no-self-contained -p:UseAppHost=false -p:RuntimeIdentifier= -p:PublishSingleFile=false -p:PublishReadyToRun=false -p:PublishAot=false -p:PublishTrimmed=false -o \"$RUNNER_TEMP/modular-pipelines-host\"",
                            Env = _options.PublishEnvironmentVariables,
                        },
                        new
                        {
                            Name = "Upload pipeline host",
                            Uses = GitHubActionVersions.UploadArtifact,
                            With = new
                            {
                                Name = "modular-pipelines-host-${{ github.run_attempt }}",
                                Path = "${{ runner.temp }}/modular-pipelines-host",
                                IfNoFilesFound = "error",
                                RetentionDays = 1,
                                IncludeHiddenFiles = true,
                            },
                        },
                    }.Where(step => step is not null),
                },
                Pipeline = new
                {
                    Needs = "initialize",
                    Strategy = new
                    {
                        FailFast = false,
                        Matrix = new
                        {
                            Include = matrix,
                        },
                    },
                    RunsOn = "${{ matrix.os }}",
                    Steps = new object?[]
                    {
                        new
                        {
                            Name = "Validate retry scope",
                            Shell = "bash",
                            Run = ValidateRetryScopeCommand,
                        },
                        CheckoutStep(),
                        SetupDotNetStep(),
                        CacheNuGetStep(),
                        new
                        {
                            Name = "Download pipeline host",
                            Uses = GitHubActionVersions.DownloadArtifact,
                            With = new
                            {
                                Name = "modular-pipelines-host-${{ github.run_attempt }}",
                                Path = "${{ runner.temp }}/modular-pipelines-host",
                            },
                        },
                        new
                        {
                            Name = "Restore runner dependencies",
                            Shell = "bash",
                            Run = $"dotnet restore {QuotedProjectPath}" + (string.IsNullOrWhiteSpace(_options.DotNetRunFramework)
                                ? string.Empty
                                : $" --property:TargetFramework={QuotePosixShellArgument(_options.DotNetRunFramework)}"),
                            Env = _options.EnvironmentVariables,
                        },
                        new
                        {
                            Name = "Run Pipeline",
                            Shell = "bash",
                            Run = $"dotnet run --project {QuotedProjectPath} -c Release{FrameworkArgument} --no-build --no-restore -p:UseAppHost=false --property:OutDir=\"$RUNNER_TEMP/modular-pipelines-host/\"",
                            Env = environmentVariables,
                        },
                    }.Where(step => step is not null),
                },
            },
        }, HyphenatedNamingConvention.Instance);

        _options.OutputPath.Folder?.Create();
        await _options.OutputPath.WriteAsync(yaml).ConfigureAwait(false);
    }

    private MatrixEntry[] BuildMatrix()
    {
        var requiredOperatingSystems = _modules
            .SelectMany(module => GetRequiredOperatingSystems(module.GetType()))
            .ToHashSet();

        var runners = Runners
            .Where(runner => requiredOperatingSystems.Contains(runner.OperatingSystem))
            .Select(static runner => runner.Runner)
            .Concat(Enumerable.Repeat(_options.DefaultRunner, _options.ExtraWorkers));

        return
        [
            .. new[] { _options.DefaultRunner }
                .Concat(runners)
                .Select((runner, index) => new MatrixEntry(index, runner)),
        ];
    }

    private static IEnumerable<Capability> GetRequiredOperatingSystems(Type moduleType)
    {
        // A module's requirement is the AND of its declarations and its condition groups. Groups that share
        // no planning-safe condition are independent, so enumerate each connected set of groups separately
        // and fold the operating systems they allow; null means unrestricted. There are only a few distinct
        // OS sets, so the fold stays small however many groups there are.
        var reachable = new Dictionary<string, HashSet<Capability>?> { [UnrestrictedKey] = null };
        var candidates = new HashSet<Capability>();
        foreach (var outcomes in GetOperatingSystemOutcomes(moduleType, candidates))
        {
            var next = new Dictionary<string, HashSet<Capability>?>();
            foreach (var current in reachable.Values)
            {
                foreach (var outcome in outcomes)
                {
                    var combined = Intersect(current, outcome);
                    if (combined is not { Count: 0 })
                    {
                        next[GetKey(combined)] = combined;
                    }
                }
            }

            reachable = next;
        }

        // Every reachable outcome the master may stamp needs a supported runner; impossible ones are skipped,
        // and unrestricted ones run on the default runner.
        var operatingSystems = new HashSet<Capability>();
        foreach (var allowedOperatingSystems in reachable.Values.OfType<HashSet<Capability>>())
        {
            EnsureSupported(allowedOperatingSystems);
            operatingSystems.UnionWith(allowedOperatingSystems);
        }

        // Candidates from sets too large to enumerate are provisioned when any reachable outcome allows them.
        operatingSystems.UnionWith(candidates.Where(candidate =>
            reachable.Values.Any(allowed => allowed?.Contains(candidate) != false)));

        return Runners
            .Select(static runner => runner.OperatingSystem)
            .Where(operatingSystems.Contains);
    }

    /// <summary>
    /// Returns, for the module's declarations and each connected set of capability-bearing condition groups,
    /// the operating systems each possible outcome allows. Outcomes where the set is false are left out
    /// because the module is then skipped.
    /// </summary>
    /// <param name="moduleType">The module type.</param>
    /// <param name="candidates">
    /// Receives operating systems of sets with more than <see cref="MaximumEnumeratedConditions"/> distinct
    /// planning-safe conditions. Such a set contributes only its least requirement, which every outcome
    /// needs and which is validated, and its named operating systems are provisioned without validation.
    /// </param>
    private static IEnumerable<IReadOnlyList<HashSet<Capability>?>> GetOperatingSystemOutcomes(
        Type moduleType,
        HashSet<Capability> candidates)
    {
        yield return [GetAllowedOperatingSystems(CapabilityConditions.GetDeclaredRequirement(moduleType).Clauses)];

        var attributes = moduleType.GetCustomAttributes(inherit: true).OfType<RunConditionAttribute>();
        var groups = ConditionFormula.ForConditionGroups(attributes)
            .Select(static group => group.Formula)
            .Where(static formula => formula.Capabilities.Any())
            .ToArray();
        foreach (var component in GetConnectedGroups(groups))
        {
            var keys = component
                .SelectMany(static formula => formula.Atoms)
                .Where(static atom => atom.IsPlanning)
                .Select(static atom => atom.Key)
                .Distinct()
                .ToArray();
            if (keys.Length > MaximumEnumeratedConditions)
            {
                // Conditions are monotone, so the all-true outcome needs the least and every outcome needs it.
                if (Evaluate(component, static _ => true).RequirementOrNone is not { } leastRequirement)
                {
                    yield return [];
                    continue;
                }

                candidates.UnionWith(component
                    .SelectMany(static formula => formula.Capabilities)
                    .Where(static capability => capability.IsOperatingSystem));
                yield return [GetAllowedOperatingSystems(leastRequirement.Clauses)];
                continue;
            }

            var outcomes = new List<HashSet<Capability>?>();
            for (var combination = 0; combination < 1 << keys.Length; combination++)
            {
                var values = keys
                    .Select((key, index) => (Key: key, Value: (combination & (1 << index)) != 0))
                    .ToDictionary(static pair => pair.Key, static pair => pair.Value, ReferenceEqualityComparer.Instance);

                // Worker-only conditions may hold on the worker, so they constrain nothing.
                if (Evaluate(component, atom => !values.TryGetValue(atom.Key, out var value) || value).RequirementOrNone is
                    { } requirement)
                {
                    outcomes.Add(GetAllowedOperatingSystems(requirement.Clauses));
                }
            }

            yield return outcomes;
        }
    }

    private static FormulaValue Evaluate(IEnumerable<ConditionFormula> formulas, Func<ConditionAtom, bool?> atomValue) =>
        formulas.Aggregate(
            FormulaValue.True,
            (result, formula) => FormulaValue.And(result, formula.Evaluate(atomValue)));

    /// <summary>
    /// Partitions condition groups into sets connected by shared planning-safe conditions.
    /// </summary>
    private static IEnumerable<IReadOnlyList<ConditionFormula>> GetConnectedGroups(IReadOnlyList<ConditionFormula> groups)
    {
        var components = new List<(HashSet<object> Keys, List<ConditionFormula> Groups)>();
        foreach (var group in groups)
        {
            var keys = group.Atoms
                .Where(static atom => atom.IsPlanning)
                .Select(static atom => atom.Key)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            var merged = (Keys: keys, Groups: new List<ConditionFormula> { group });
            foreach (var component in components.Where(component => component.Keys.Overlaps(keys)).ToArray())
            {
                merged.Keys.UnionWith(component.Keys);
                merged.Groups.AddRange(component.Groups);
                components.Remove(component);
            }

            components.Add(merged);
        }

        return components.Select(static component => (IReadOnlyList<ConditionFormula>) component.Groups);
    }

    private static HashSet<Capability>? Intersect(HashSet<Capability>? left, HashSet<Capability>? right)
    {
        if (left is null || right is null)
        {
            return left ?? right;
        }

        var intersection = new HashSet<Capability>(left);
        intersection.IntersectWith(right);
        return intersection;
    }

    private static string GetKey(HashSet<Capability>? operatingSystems) =>
        operatingSystems is null
            ? UnrestrictedKey
            : string.Join('|', operatingSystems.Select(static capability => capability.Name).Order(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Returns the operating systems allowed by clauses that list only operating systems, or
    /// <c>null</c> when no clause restricts the operating system.
    /// </summary>
    private static HashSet<Capability>? GetAllowedOperatingSystems(IEnumerable<IReadOnlyList<Capability>> clauses)
    {
        HashSet<Capability>? allowedOperatingSystems = null;
        foreach (var clause in clauses.Where(static clause =>
                     clause.All(static capability => capability.IsOperatingSystem)))
        {
            if (allowedOperatingSystems is null)
            {
                allowedOperatingSystems = [.. clause];
            }
            else
            {
                allowedOperatingSystems.IntersectWith(clause);
            }
        }

        return allowedOperatingSystems;
    }

    private static void EnsureSupported(IReadOnlyCollection<Capability> operatingSystems)
    {
        if (!Runners.Any(runner => operatingSystems.Contains(runner.OperatingSystem)))
        {
            throw new InvalidOperationException(
                "Distributed GitHub workflows do not support the required operating-system capability " +
                $"'{string.Join(" | ", operatingSystems)}'.");
        }
    }

    private static object CheckoutStep() => new
    {
        Name = "Checkout",
        Uses = GitHubActionVersions.Checkout,
        With = new { FetchDepth = 0, PersistCredentials = false },
    };

    private object SetupDotNetStep() => new
    {
        Name = "Setup .NET SDK",
        Uses = GitHubActionVersions.SetupDotNet,
        With = new { DotnetVersion = _options.DotNetVersion },
    };

    private object? CacheNuGetStep() => !_options.CacheNuGet
        ? null
        : new
        {
            Name = "Cache NuGet",
            Uses = GitHubActionVersions.Cache,
            With = new
            {
                Path = "~/.nuget/packages",
                Key = "${{ runner.os }}-nuget-${{ hashFiles('**/*.csproj') }}",
                RestoreKeys = "${{ runner.os }}-nuget-",
            },
        };

    private string QuotedProjectPath => QuotePosixShellArgument(_options.PipelineProjectPath.OriginalPath.Replace('\\', '/'));

    private string FrameworkArgument => string.IsNullOrWhiteSpace(_options.DotNetRunFramework)
        ? string.Empty
        : $" --framework {QuotePosixShellArgument(_options.DotNetRunFramework)}";

    private static string QuotePosixShellArgument(string value) =>
        $"'{value.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";

    private void ValidateOptions()
    {
        if (_options.Backend != DistributedBackend.Redis)
        {
            throw new NotSupportedException($"Distributed backend '{_options.Backend}' is not supported.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(_options.ExtraWorkers);
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.DotNetVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.DefaultRunner);
        ArgumentNullException.ThrowIfNull(_options.OutputPath);
        ArgumentNullException.ThrowIfNull(_options.PipelineProjectPath);
        ArgumentNullException.ThrowIfNull(_options.TriggerCondition);
    }

    private sealed record MatrixEntry(int Instance, string Os);
}
