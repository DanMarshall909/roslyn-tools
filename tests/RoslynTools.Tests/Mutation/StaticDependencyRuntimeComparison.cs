using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynTools.Tests.Infrastructure;
using Shouldly;
using static RoslynTools.Tests.Mutation.StaticDependencyMappingIntroductionConstructorChainTests;

namespace RoslynTools.Tests.Mutation;

// Runs original and candidate programs, so a test can show what a conversion keeps or changes
// rather than only that the candidate compiles.
internal static class StaticDependencyRuntimeComparison
{
    // Calls two bound callers through the real adapter, with real files. %DATA% names the folder
    // that holds them.
    internal const string CallersProbe = """
        namespace Fixture;
        internal static class RunProbe
        {
            internal static string Run()
            {
                var path = System.IO.Path.Combine(@"%DATA%", "data");
                IReader reader = new BclReader();
                return Callers.First(3, reader, path) + "|" + Callers.Second(reader, path);
            }
        }
        """;

    // The recorder answers every read from memory and keeps the order of the reads. A static call
    // that the candidate still makes is recorded as a bypass, which the original never records.
    private const string Recorder = """
        namespace Fixture;
        internal static class ReadLog
        {
            internal static readonly System.Collections.Generic.List<string> Events = new();
            internal static string Read(string path) { Events.Add("read " + path); return "<" + path + ">"; }
            internal static string Bypass(string path) { Events.Add("bypass " + path); return "<" + path + ">"; }
        }
        internal sealed class RecordingReader : IReader
        {
            public string ReadAllText(string path) => ReadLog.Read(path);
        }
        """;

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<string, string> CallersProbeFiles = new(StringComparer.Ordinal)
    {
        ["data"] = "D",
        ["data-root"] = "R",
        ["settings.json"] = "S"
    };

    // Requires the same result from the bound callers with real files, and the same reads, values and
    // exceptions from every constructor and member of the fixture. Both programs get their probes
    // only here, never in the solution the planner sees.
    internal static async Task AssertSameRunAsync(Solution original, Solution published, string because,
        string probe = CallersProbe, IReadOnlyDictionary<string, string>? files = null)
    {
        await InFolderAsync(files ?? CallersProbeFiles, async folder =>
        {
            var source = probe.Replace("%DATA%", folder, StringComparison.Ordinal);
            var before = await RunProbeAsync(WithSource(original, "RunProbe.cs", source), "Fixture.RunProbe");
            var after = await RunProbeAsync(WithSource(published, "RunProbe.cs", source), "Fixture.RunProbe");
            before.ShouldNotBeNull(because);
            after.ShouldBe(before, because);
            return true;
        });

        var expected = await ObserveAsync(original, "Read");
        expected.ShouldContain("read ", Case.Sensitive, because + ": the original must read through the mapped method");
        (await ObserveAsync(published, "Bypass")).ShouldBe(expected, because);
    }

    // What a probe returns under the given preprocessor symbols, or the errors that stop it compiling.
    internal static Task<string> OutcomeAsync(Solution solution, string probe, params string[] symbols) =>
        InFolderAsync(CallersProbeFiles, async folder =>
        {
            var project = solution.Projects.Single();
            var configured = WithSource(solution.WithProjectParseOptions(project.Id,
                    ((CSharpParseOptions)project.ParseOptions.ShouldNotBeNull()).WithPreprocessorSymbols(symbols)),
                "RunProbe.cs", probe.Replace("%DATA%", folder, StringComparison.Ordinal));
            var errors = (await configured.Projects.Single().GetCompilationAsync()).ShouldNotBeNull().GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Select(diagnostic => diagnostic.Id).ToArray();
            return errors.Length != 0 ? DoesNotCompile + string.Join(",", errors)
                : Convert.ToString(await RunProbeAsync(configured, "Fixture.RunProbe"), System.Globalization.CultureInfo.InvariantCulture)!
                    .Replace(folder, "<dir>", StringComparison.Ordinal);
        });

    internal const string DoesNotCompile = "does not compile: ";

    private static async Task<T> InFolderAsync<T>(IReadOnlyDictionary<string, string> files, Func<string, Task<T>> run)
    {
        var folder = Path.Combine(Path.GetTempPath(), "rt153-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var (name, text) in files)
                await File.WriteAllTextAsync(Path.Combine(folder, name), text);
            return await run(folder);
        }
        finally
        {
            TestDirectories.DeleteRecursive(folder);
        }
    }

    private static Solution WithSource(Solution solution, string name, string source) => solution.AddDocument(
        DocumentId.CreateNewId(solution.Projects.Single(project => project.Name == StaticDependencyReuseFixture.ProjectName).Id),
        name, SourceText.From(source));

    // Redirects the consumer's calls to the mapped static method, then calls everything.
    private static async Task<string> ObserveAsync(Solution solution, string redirect)
    {
        var recorded = WithSource(solution, "ReadLog.cs", Recorder);
        foreach (var document in solution.Projects.Single(project => project.Name == StaticDependencyReuseFixture.ProjectName).Documents)
        {
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            var callees = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => model.GetSymbolInfo(call).Symbol?.GetDocumentationCommentId() == StaticDependencyReuseFixture.SourceId
                    && model.GetEnclosingSymbol(call.SpanStart)?.ContainingType?.GetDocumentationCommentId()
                        == StaticDependencyReuseFixture.ConsumerId)
                .Select(call => call.Expression).ToArray();
            if (callees.Length != 0)
                recorded = recorded.WithDocumentSyntaxRoot(document.Id, root.ReplaceNodes(callees, (_, current) =>
                    SyntaxFactory.ParseExpression("global::Fixture.ReadLog." + redirect).WithTriviaFrom(current)));
        }
        return await RunProgramAsync(recorded, CallEverything);
    }

    private static string CallEverything(Assembly program)
    {
        var events = (List<string>)program.GetType("Fixture.ReadLog", throwOnError: true)!
            .GetField("Events", Declared | BindingFlags.Static).ShouldNotBeNull().GetValue(null).ShouldNotBeNull();
        var reader = Activator.CreateInstance(program.GetType("Fixture.RecordingReader", throwOnError: true)!, nonPublic: true)!;
        var contract = program.GetType("Fixture.IReader", throwOnError: true)!;
        var consumer = program.GetType("Fixture.Consumer", throwOnError: true)!;
        foreach (var constructor in consumer.GetConstructors(Declared | BindingFlags.Instance).OrderBy(Signature, StringComparer.Ordinal))
        {
            foreach (var flag in new[] { true, false })
            {
                if (Call(constructor, null, flag) is not { } instance)
                    continue;
                foreach (var field in consumer.GetFields(Declared | BindingFlags.Instance).Where(field => field.FieldType != contract)
                             .OrderBy(field => field.Name, StringComparer.Ordinal))
                    events.Add("field " + field.Name + " = " + Describe(field.GetValue(instance)));
                foreach (var method in Methods(consumer, BindingFlags.Instance))
                    Call(method, instance, flag);
            }
        }
        foreach (var type in program.GetTypes().Where(type => type is { IsAbstract: true, IsSealed: true, Namespace: "Fixture" }
                     && type.Name != "ReadLog" && !Generated(type)).OrderBy(type => type.Name, StringComparer.Ordinal))
        {
            foreach (var method in Methods(type, BindingFlags.Static))
                Call(method, null, flag: true);
        }
        return string.Join("\n", events);

        MethodInfo[] Methods(Type type, BindingFlags scope) => type.GetMethods(Declared | scope)
            .Where(method => !Generated(method)).OrderBy(Signature, StringComparer.Ordinal).ToArray();

        // The introduced parameter is the one intended difference, so a signature leaves readers out.
        string Signature(MethodBase method) => method.Name + "(" + string.Join(", ", method.GetParameters()
            .Where(parameter => parameter.ParameterType != contract).Select(parameter => parameter.ParameterType.Name)) + ")";

        object? Call(MethodBase method, object? instance, bool flag)
        {
            var name = method.DeclaringType!.Name + "." + Signature(method) + (flag ? " true" : " false");
            object?[] arguments;
            try
            {
                if (method is MethodInfo { IsGenericMethodDefinition: true } generic)
                    method = generic.MakeGenericMethod(generic.GetGenericArguments().Select(_ => typeof(int)).ToArray());
                arguments = method.CallingConvention.HasFlag(CallingConventions.VarArgs) ? throw new NotSupportedException("variable arguments")
                    : method.GetParameters().Select(parameter => Argument(parameter.ParameterType, flag)).ToArray();
            }
            catch (Exception error) when (error is NotSupportedException or ArgumentException)
            {
                events.Add("not called: " + name);
                return null;
            }
            events.Add("call " + name);
            try
            {
                var result = method is ConstructorInfo constructor ? constructor.Invoke(arguments) : method.Invoke(instance, arguments);
                events.Add("returns " + Describe(result));
                return result;
            }
            catch (TargetInvocationException error)
            {
                events.Add("throws " + error.InnerException!.GetType().Name + ": " + error.InnerException.Message);
                return null;
            }
            catch (NotSupportedException error)
            {
                // Reflection cannot pass or return a ref struct.
                events.Add("not callable: " + error.Message);
                return null;
            }
        }

        object? Argument(Type type, bool flag) => type == contract ? reader
            : type == typeof(string) || type == typeof(object) ? "data"
            : type == typeof(bool) ? flag
            : type == typeof(int) ? 3
            : type == typeof(string[]) ? new[] { "data" }
            : type == typeof(Type) ? typeof(int)
            : type == typeof(Exception) ? new InvalidOperationException("failed")
            : type is { IsValueType: true, IsByRefLike: false } ? RuntimeHelpers.GetUninitializedObject(type)
            : throw new NotSupportedException(type.Name);
    }

    private static bool Generated(MemberInfo member) => member.Name.Contains('<', StringComparison.Ordinal)
        || member.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) && !member.Name.StartsWith("get_", StringComparison.Ordinal);

    private static string Describe(object? value) => value switch
    {
        null => "null",
        string text => "\"" + text + "\"",
        IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Take(20).Select(Describe)) + "]",
        _ => value.ToString() ?? "null"
    };
}
