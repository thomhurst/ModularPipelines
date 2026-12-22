using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.Caching;
using ModularPipelines.Configuration;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Enums;
using ModularPipelines.Extensions;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.TestHelpers;
using ModularPipelines.UnitTests.FileSystem;

namespace ModularPipelines.UnitTests.Caching;

public class CacheInputExclusionTests
{
    [CacheInputs("**/*.txt")]
    private sealed class ExcludingModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithCacheInputs("!ignored/**");

        protected internal override Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken) =>
            Task.FromResult("result");
    }

    [Test]
    [Arguments("!node_modules/**", "bin/a.cs,node_modules.cs,src/a.cs,src/a.g.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("!node_modules", "bin/a.cs,node_modules.cs,src/a.cs,src/a.g.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("!node_modules/", "bin/a.cs,node_modules.cs,src/a.cs,src/a.g.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("  ! node_modules/**", "bin/a.cs,node_modules.cs,src/a.cs,src/a.g.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("!missing/nested", "bin/a.cs,node_modules.cs,node_modules/a.cs,node_modules/pkg/b.cs,src/a.cs,src/a.g.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("!**/node_modules/**", "bin/a.cs,node_modules.cs,src/a.cs,src/a.g.cs,src/bin/a.cs")]
    [Arguments("!**/node_modules/", "bin/a.cs,node_modules.cs,src/a.cs,src/a.g.cs,src/bin/a.cs")]
    [Arguments("!**/*.g.cs", "bin/a.cs,node_modules.cs,node_modules/a.cs,node_modules/pkg/b.cs,src/a.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("!src/a.cs", "bin/a.cs,node_modules.cs,node_modules/a.cs,node_modules/pkg/b.cs,src/a.g.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("!*/**", "node_modules.cs")]
    [Arguments("!*", "bin/a.cs,node_modules/a.cs,node_modules/pkg/b.cs,src/a.cs,src/a.g.cs,src/bin/a.cs,src/node_modules/a.cs")]
    [Arguments("!**", "")]
    public async Task Exclusion_Removes_Only_Matching_Files(string exclusion, string expected)
    {
        using var directory = new TemporaryDirectory();
        directory.Write(
            "node_modules.cs",
            "node_modules/a.cs",
            "node_modules/pkg/b.cs",
            "src/a.cs",
            "src/a.g.cs",
            "src/bin/a.cs",
            "src/node_modules/a.cs",
            "bin/a.cs");

        var expectedFiles = expected.Split(',', StringSplitOptions.RemoveEmptyEntries);

        using (Assert.Multiple())
        {
            // Declaration order does not matter.
            await Assert.That(directory.Resolve("**/*.cs", exclusion)).IsEquivalentTo(expectedFiles);
            await Assert.That(directory.Resolve(exclusion, "**/*.cs")).IsEquivalentTo(expectedFiles);
        }
    }

    [Test]
    public async Task Exclusion_Applies_To_Inputs_Without_Wildcards()
    {
        using var directory = new TemporaryDirectory();
        directory.Write("src/a.cs", "src/bin/a.cs", "node_modules/pkg/a.cs");

        var files = directory.Resolve("src", "node_modules/pkg", "node_modules/pkg/a.cs", "!node_modules/**", "!**/bin/**");

        await Assert.That(files).IsEquivalentTo(["src/a.cs"]);
    }

    [Test]
    public async Task File_Globs_Do_Not_Exclude_Directories_And_Tree_Globs_Do_Not_Exclude_Files()
    {
        using var directory = new TemporaryDirectory();
        directory.Write("generated.cs/a.txt", "bin");

        await Assert.That(directory.Resolve("**/*", "!**/*.cs", "!bin/**"))
            .IsEquivalentTo(["bin", "generated.cs/a.txt"]);
    }

    [Test]
    [Arguments("!node_modules/**")]
    [Arguments("!node_modules")]
    public async Task Excluded_Directories_Are_Not_Opened(string exclusion)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Uses Unix file modes to make a directory unreadable.");
            return;
        }

        using var directory = new TemporaryDirectory();
        directory.Write("a.cs", "node_modules/a.cs");
        var excluded = Path.Combine(directory.Root, "node_modules");
        var mode = System.IO.File.GetUnixFileMode(excluded);
        System.IO.File.SetUnixFileMode(excluded, UnixFileMode.None);

        try
        {
            await Assert.That(directory.Resolve("**/*.cs", exclusion)).IsEquivalentTo(["a.cs"]);
        }
        finally
        {
            System.IO.File.SetUnixFileMode(excluded, mode);
        }
    }

    [Test]
    [Arguments("!ignored/**")]
    [Arguments("!./ignored/**")]
    [Arguments("!././/ignored/**")]
    [Arguments("!./ignored")]
    public async Task Exclusions_Ignore_Leading_Current_Directory_Segments(string exclusion)
    {
        using var directory = new TemporaryDirectory();
        directory.Write("a.cs", "ignored/a.cs", "ignored/nested/b.cs");

        await Assert.That(directory.Resolve("**/*.cs", exclusion)).IsEquivalentTo(["a.cs"]);
    }

    [Test]
    public async Task Inputs_Ignore_Leading_Current_Directory_Segments()
    {
        using var directory = new TemporaryDirectory();
        directory.Write("!a.cs", "src/b.cs");

        await Assert.That(directory.Resolve("./!*.cs", "./src/**/*.cs")).IsEquivalentTo(["!a.cs", "src/b.cs"]);
    }

    [Test]
    public async Task Tree_Exclusion_Keeps_File_With_Backslash_In_Its_Name()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("A backslash is a directory separator on Windows.");
            return;
        }

        using var directory = new TemporaryDirectory();
        directory.Write("bin\\a.cs", "bin/b.cs");

        var files = ModuleCacheFileResolver.ResolveInputFiles(directory.Root, ["**/*.cs", "!bin/**"], maximumFiles: 100);

        await Assert.That(files).IsEquivalentTo([Path.Combine(directory.Root, "bin\\a.cs")]);
    }

    [Test]
    public async Task Wildcard_Scan_Opens_Only_The_Directory_Before_The_Wildcard()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Uses Unix file modes to make a directory unreadable.");
            return;
        }

        using var directory = new TemporaryDirectory();
        directory.Write("src/a.cs", "other/nested/b.cs");
        var other = Path.Combine(directory.Root, "other");
        var mode = System.IO.File.GetUnixFileMode(other);
        System.IO.File.SetUnixFileMode(other, UnixFileMode.None);

        try
        {
            using (Assert.Multiple())
            {
                await Assert.That(directory.Resolve("src/**/*.cs")).IsEquivalentTo(["src/a.cs"]);

                // An unreadable input must not be treated as missing.
                Assert.Throws<UnauthorizedAccessException>(() => directory.Resolve("other/nested/*.cs"));
            }
        }
        finally
        {
            System.IO.File.SetUnixFileMode(other, mode);
        }
    }

    [Test]
    public async Task Overlapping_Wildcard_Scans_Return_Each_File_Once()
    {
        using var directory = new TemporaryDirectory();
        directory.Write("src/a.cs", "src/nested/b.cs", "src2/c.cs", "test/d.cs", "other/e.cs");

        var files = directory.Resolve(
            "src/nested/*.cs", "src/**/*.cs", "src/**/b.cs", "src2/*.cs", "test/*.cs", "missing/*.cs", "src/a.cs/*.cs");

        await Assert.That(files).IsEquivalentTo(["src/a.cs", "src/nested/b.cs", "src2/c.cs", "test/d.cs"]);
    }

    [Test]
    public async Task Wildcard_Scan_Beneath_An_Excluded_Directory_Returns_Nothing()
    {
        using var directory = new TemporaryDirectory();
        directory.Write("src/a.cs", "node_modules/pkg/nested/b.cs");

        await Assert.That(directory.Resolve("src/*.cs", "node_modules/pkg/**/*.cs", "!node_modules/**"))
            .IsEquivalentTo(["src/a.cs"]);
    }

    [Test]
    public async Task Artifact_Wildcard_Scan_Does_Not_Follow_A_Linked_Search_Root()
    {
        using var directory = new TemporaryDirectory();
        using var external = new TemporaryDirectory();
        external.Write("nested/a.cs");
        SymbolicLinkTestHelper.CreateOrSkip(() => Directory.CreateSymbolicLink(
            Path.Combine(directory.Root, "linked"),
            external.Root));

        using (Assert.Multiple())
        {
            await Assert.That(ModuleCacheFileResolver.ResolveFiles(directory.Root, ["linked/**/*.cs"], maximumFiles: 100)).IsEmpty();
            await Assert.That(ModuleCacheFileResolver.ResolveDirectories(directory.Root, ["linked/**"], maximumDirectories: 100)).IsEmpty();
        }
    }

    [Test]
    public async Task Links_Are_Rejected_Only_Outside_Exclusions()
    {
        using var directory = new TemporaryDirectory();
        using var external = new TemporaryDirectory();
        directory.Write("a.cs", "node_modules/b.cs");
        external.Write("c.cs");
        SymbolicLinkTestHelper.CreateOrSkip(() => Directory.CreateSymbolicLink(
            Path.Combine(directory.Root, "node_modules", "linked"),
            external.Root));

        using (Assert.Multiple())
        {
            await Assert.That(directory.Resolve("**/*.cs", "!node_modules/**")).IsEquivalentTo(["a.cs"]);
            await Assert.That(directory.Resolve(".", "!node_modules/linked")).IsEquivalentTo(["a.cs", "node_modules/b.cs"]);
            Assert.Throws<InvalidOperationException>(() => directory.Resolve("**/*.cs", "!bin/**"));
        }
    }

    [Test]
    public async Task Exclusions_Without_Inputs_Are_Rejected()
    {
        using var directory = new TemporaryDirectory();

        var exception = Assert.Throws<InvalidOperationException>(() => directory.Resolve("!bin/**"));

        await Assert.That(exception.Message).Contains("only exclusion patterns");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("!")]
    [Arguments(" ! ")]
    public async Task Empty_Patterns_Are_Rejected(string pattern)
    {
        var attributeException = Assert.Throws<ArgumentException>(() => new CacheInputsAttribute("**/*.cs", pattern));
        var builderException = Assert.Throws<ArgumentException>(() =>
            new ModularPipelines.ModuleConfigurationBuilder().WithCacheInputs("**/*.cs", pattern));

        using (Assert.Multiple())
        {
            await Assert.That(attributeException.ParamName).IsEqualTo("patterns");
            await Assert.That(builderException.ParamName).IsEqualTo("patterns");
        }
    }

    [Test]
    public async Task Fluent_Inputs_Accumulate_And_Enable_Caching()
    {
        var configuration = new ModularPipelines.ModuleConfigurationBuilder()
            .WithCacheInputs("**/*.cs", "!bin/**")
            .WithCacheInputs("*.md")
            .Build();

        using (Assert.Multiple())
        {
            await Assert.That(configuration.CacheEnabled).IsTrue();
            await Assert.That(configuration.CacheInputPatterns).IsEquivalentTo(["**/*.cs", "!bin/**", "*.md"]);
        }
    }

    [Test]
    public async Task Fluent_Exclusion_Applies_To_Attribute_Inputs_In_A_Pipeline()
    {
        using var directory = new TemporaryDirectory();
        directory.Write("input.txt", "ignored/a.txt");

        var first = await RunAsync(directory.Root);
        directory.Write("ignored/b.txt");
        var afterExcludedChange = await RunAsync(directory.Root);
        directory.Write("other.txt");
        var afterInputChange = await RunAsync(directory.Root);

        using (Assert.Multiple())
        {
            await Assert.That(first).IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That(afterExcludedChange).IsEqualTo(ModuleStatus.RestoredFromCache);
            await Assert.That(afterInputChange).IsEqualTo(ModuleStatus.Succeeded);
        }
    }

    private static async Task<ModuleStatus> RunAsync(string workingDirectory)
    {
        await using var host = await TestPipelineBuilder.Create()
            .AddModuleCache<FileSystemModuleCache>(options => options with
            {
                WorkingDirectory = workingDirectory,
                CacheDirectory = Path.Combine(workingDirectory, "cache"),
            })
            .AddModule<ExcludingModule>()
            .BuildAsync();

        await host.RunAsync();
        return host.Services
            .GetRequiredService<IModuleResultRegistry>()
            .GetResult(typeof(ExcludingModule))!
            .Status;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("ModularPipelines-cache-exclusions-").FullName;

        public void Write(params string[] relativePaths)
        {
            foreach (var relativePath in relativePaths)
            {
                var path = Path.Combine(Root, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllText(path, relativePath);
            }
        }

        public string[] Resolve(params string[] patterns) =>
            [.. ModuleCacheFileResolver.ResolveInputFiles(Root, patterns, maximumFiles: 100)
                .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))];

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
