using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Shouldly;
using static RoslynTools.Tests.Mutation.StaticDependencyMappingIntroductionAdmissionTests;
using static RoslynTools.Tests.Mutation.StaticDependencyMappingIntroductionConstructorChainTests;
using static RoslynTools.Tests.Mutation.StaticDependencyRuntimeComparison;

namespace RoslynTools.Tests.Mutation;

// The admission tests rely on this comparison to notice a wrong conversion, so each fault here must
// fail it. Every corrupted program still compiles.
public sealed class StaticDependencyRuntimeComparisonTests
{
    private const string Wide = "        _ = System.IO.File.ReadAllText(path).Trim().ToUpperInvariant() + path + path;";

    [Theory]
    [InlineData("root keeps the static call", "Consumer.cs", "this._reader.ReadAllText(path: path + \"-root\")", "FileAlias.ReadAllText(path: path + \"-root\")")]
    [InlineData("root reads another path", "Consumer.cs", "+ \"-root\"", "+ \"-other\"")]
    [InlineData("forwarding body drops its read", "Consumer.Forward.cs", "var forwarded = this._reader.ReadAllText(path);", "var forwarded = path;")]
    [InlineData("forwarding body keeps the static call", "Consumer.Forward.cs", "this._reader.ReadAllText(path)", "System.IO.File.ReadAllText(path)")]
    [InlineData("wide forwarding body drops its read", "Consumer.Forward.cs", "this._reader.ReadAllText(path)", "path", "Consumer.Forward.cs", Wide)]
    [InlineData("parameterless constructor forwards another value", "Consumer.Entry.cs", "\"zero\"", "\"one\"")]
    [InlineData("flag constructor inverts its choice", "Consumer.Forward.cs", "flag ? \"yes\" : \"no\"", "flag ? \"no\" : \"yes\"")]
    [InlineData("unchanged member returns another value", "Other.cs", "typeof(Other).Name", "typeof(Other).FullName!", "Other.cs",
        "namespace Fixture;\ninternal static class Other { internal static string Category => typeof(Other).Name; }\n")]
    [InlineData("caller reads another path", "Callers.cs", "consumer.Read(\"zero\")", "consumer.Read(\"one\")")]
    public async Task notices_a_wrong_conversion(string name, string file, string published, string fault,
        string? changed = null, string? source = null)
    {
        Dictionary<string, string>? files = null;
        if (changed is not null)
            files = Override(changed, source == Wide ? Forward.Replace(
                "        var forwarded = System.IO.File.ReadAllText(path);\n        _ = forwarded;", source, StringComparison.Ordinal) : source!);
        await AssertNoticedAsync(files, name, file, published, fault);
    }

    // CoreCLR implements the vararg calling convention only on Windows.
    [SkippableFact]
    public async Task notices_a_lost_variable_argument()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        await AssertNoticedAsync(Override("Consumer.Forward.cs", Forward
                .Replace("        _ = forwarded;", "        _ = forwarded;\n        Variable(__arglist(1, 2));", StringComparison.Ordinal)
                .Replace("    internal Consumer(bool flag)", RecordingVariable + "    internal Consumer(bool flag)", StringComparison.Ordinal)),
            "lost variable argument", "Consumer.Forward.cs", "__arglist(1, 2)", "__arglist(1)");
    }

    private static async Task AssertNoticedAsync(Dictionary<string, string>? files, string name, string file, string published, string fault)
    {
        using var fixture = await CreateAsync(files);
        // The correct conversion passes, so a failure below comes from the fault.
        var correct = await AssertPreparedAsync(fixture, name);
        var document = StaticDependencyReuseFixture.Document(correct, file);
        var text = (await document.GetTextAsync()).ToString();
        text.Split(published).Length.ShouldBe(2, name + " must change exactly one place in:\n" + text);
        var corrupted = correct.WithDocumentText(document.Id, SourceText.From(text.Replace(published, fault, StringComparison.Ordinal)));
        await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

        (await Record.ExceptionAsync(() => AssertSameRunAsync(fixture.Solution, corrupted, name))).ShouldNotBeNull(name);
    }
}
