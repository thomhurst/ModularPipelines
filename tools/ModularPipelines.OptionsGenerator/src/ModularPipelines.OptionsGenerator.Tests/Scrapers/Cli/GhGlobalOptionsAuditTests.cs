using Microsoft.Extensions.Logging.Abstractions;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.TypeDetection;
using ModularPipelines.OptionsGenerator.Scrapers.Cli;

namespace ModularPipelines.OptionsGenerator.Tests.Scrapers.Cli;

public class GhGlobalOptionsAuditTests
{
    [Test]
    public async Task Root_Control_Actions_Do_Not_Become_Inherited_Settings()
    {
        var rootHelp = Fixture("root");
        var flags = rootHelp.ReplaceLineEndings("\n").Split('\n')
            .SkipWhile(line => line != "FLAGS")
            .Skip(1)
            .TakeWhile(line => line != "EXAMPLES")
            .Where(line => line.TrimStart().StartsWith("--", StringComparison.Ordinal))
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);

        await Assert.That(flags).IsEquivalentTo(["--help", "--version"]);
        await Assert.That(new AuditScraper().Globals(rootHelp)).IsEmpty();
    }

    [Test]
    public async Task Repository_Selection_Remains_On_The_Issue_Command()
    {
        var command = await new AuditScraper().Parse(["gh", "issue", "list"], Fixture("issue list"));
        var repository = command!.Options.Single(option => option.SwitchName == "--repo");
        await Assert.That(repository.ShortForm).IsEqualTo("-R");
        await Assert.That(repository.IsFlag).IsFalse();
        await Assert.That(repository.AcceptsMultipleValues).IsFalse();
        await Assert.That(repository.CSharpType).IsEqualTo("string?");
    }

    [Test]
    [Arguments("auth status")]
    [Arguments("config get")]
    [Arguments("api")]
    public async Task Unrelated_Commands_Do_Not_Gain_Repository_Selection(string name)
    {
        var command = await new AuditScraper().Parse(["gh", .. name.Split(' ')], Fixture(name));
        await Assert.That(command).IsNotNull();
        await Assert.That(command!.Options.Any(option => option.SwitchName == "--repo")).IsFalse();
    }

    [Test]
    [Arguments("--recursive", "-r", "Recursively copy directories")]
    [Arguments("--expand", "-e", "Expand remote file names on remote shell")]
    public async Task Codespace_Copy_Preserves_Boolean_Switches(string name, string alias, string description)
    {
        var help = Fixture("codespace cp", "2.105.0");
        var command = await new AuditScraper().Parse(["gh", "codespace", "cp"], help);
        var option = command!.Options.Single(option => option.SwitchName == name);

        await Assert.That(option.ShortForm).IsEqualTo(alias);
        await Assert.That(option.IsFlag).IsTrue();
        await Assert.That(option.Description).IsEqualTo(description);
    }

    private static string Fixture(string command, string version = "2.98.0") => File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "Gh", version, command.Replace(' ', '-') + ".txt"));

    private sealed class AuditScraper() : GhCliScraper(
        new ProcessCliCommandExecutor(NullLogger<ProcessCliCommandExecutor>.Instance),
        new HelpTextCache(NullLogger<HelpTextCache>.Instance),
        NullLogger<GhCliScraper>.Instance)
    {
        public IReadOnlyList<CliOptionDefinition> Globals(string help) => ParseGlobalOptions(help);

        public Task<CliCommandDefinition?> Parse(string[] path, string help) =>
            ParseCommandAsync(path, help, ParseUsageSynopsis(path, help), CancellationToken.None);
    }
}
