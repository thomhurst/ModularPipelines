using System.Reflection;
using ModularPipelines.TestHelpers;
using ReflectionAssembly = System.Reflection.Assembly;

namespace ModularPipelines.GeneratedOptions.UnitTests;

public class GeneratedOptionsSmokeTests
{
    public static IEnumerable<Type> OptionsTypes()
    {
        var assemblyName = ReflectionAssembly.GetExecutingAssembly()
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "GeneratedOptionsAssembly")
            .Value!;
        var optionsTypes = GeneratedOptionsSmokeTestHarness.GetOptionsTypes(ReflectionAssembly.Load(assemblyName));
        if (optionsTypes.Count == 0)
        {
            throw new InvalidOperationException($"No command-line options types found in {assemblyName}.");
        }

        return optionsTypes;
    }

    [Test]
    [MethodDataSource(nameof(OptionsTypes))]
    [DisplayName("$optionsType renders expected arguments")]
    public void Options_Record_Renders_Expected_Arguments(Type optionsType) =>
        GeneratedOptionsSmokeTestHarness.ValidateOptionsType(optionsType);
}
