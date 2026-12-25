using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using RoslynTools.Core;
using RoslynTools.Core.CommandDescriptors;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Models;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests.Mcp.Daemon;

/// <summary>
///     Every MCP response now crosses the daemon pipe, so each response type must survive JSON
///     without losing a value: a type that only ever ran in-process was never held to that.
/// </summary>
public sealed class DaemonResponseRoundTripTests
{
    [Fact]
    public void Mutation_result_keeps_its_status_value_paths_and_diagnostics()
    {
        var rename = new RenameResult("Example.Run", "Execute", 1, ["Widget.cs"], false, ["edit"], []);
        var original = MutationExecutionResult<RenameOperationResult>.DryRun(
            new RenameOperationResult(RenameOperationMode.Single, [rename], 2),
            ["Widget.cs"],
            [
                new MutationDiagnostic(
                    MutationDiagnosticSeverity.Warning,
                    "Check the caller.",
                    "RT1",
                    new Dictionary<string, string> { ["file"] = "Widget.cs" })
            ]);

        var returned = CrossDaemonPipe(original, original.GetType())
            .ShouldBeOfType<MutationExecutionResult<RenameOperationResult>>();

        returned.Status.ShouldBe(MutationExecutionStatus.DryRun);
        returned.AffectedPaths.ShouldBe(["Widget.cs"]);
        var value = returned.Value.ShouldNotBeNull();
        value.Skipped.ShouldBe(2);
        value.Renames.ShouldHaveSingleItem().NewName.ShouldBe("Execute");
        var diagnostic = returned.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(MutationDiagnosticSeverity.Warning);
        diagnostic.Context.ShouldNotBeNull()["file"].ShouldBe("Widget.cs");
    }

    public static TheoryData<string> McpVisibleTools()
    {
        using var provider = McpTestHost.CreateProvider();
        return new TheoryData<string>(provider.GetRequiredService<ApplicationCommandCatalog>()
            .All.Where(descriptor => descriptor.McpVisible)
            .Select(descriptor => descriptor.ToolName)
            .Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(McpVisibleTools))]
    public void Response_type_survives_the_daemon_pipe(string toolName)
    {
        using var provider = McpTestHost.CreateProvider();
        provider.GetRequiredService<ApplicationCommandCatalog>()
            .TryGetByToolName(toolName, out var descriptor).ShouldBeTrue();
        var responseType = descriptor.Port!.ResponseType;
        var original = SampleValues.Create(responseType).ShouldNotBeNull();

        var returned = CrossDaemonPipe(original, responseType);

        JsonSerializer.Serialize(returned, responseType, DaemonRpcJson.Options)
            .ShouldBe(JsonSerializer.Serialize(original, responseType, DaemonRpcJson.Options));
    }

    private static object? CrossDaemonPipe(object value, Type responseType)
    {
        var response = new DaemonRpcResponse(
            DaemonRpcProtocol.CurrentVersion,
            "request",
            DaemonRpcJson.SerializeExecution(new CommandExecutionResult(value, [])));
        var line = JsonSerializer.Serialize(response, DaemonRpcJson.Options);
        return JsonSerializer.Deserialize<DaemonRpcResponse>(line, DaemonRpcJson.Options)!
            .Result!.Value.GetProperty("data").Deserialize(responseType, DaemonRpcJson.Options);
    }

    /// <summary>Fills a type with non-default values, so a member JSON drops shows as a difference.</summary>
    private static class SampleValues
    {
        // Deep enough for every nested result; the bound ends types that contain themselves.
        private const int MaximumDepth = 8;
        private const int SampleNumber = 7;
        private const string SampleText = "sample";

        internal static object? Create(Type type, int depth = 0)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type == typeof(string) || type == typeof(object))
            {
                return SampleText;
            }

            if (type == typeof(bool))
            {
                return true;
            }

            if (type == typeof(MutationExecutionStatus))
            {
                // The only previewed state that may carry the affected paths being sampled.
                return MutationExecutionStatus.DryRun;
            }

            if (type.IsEnum)
            {
                return Enum.GetValues(type).Cast<object>().Last();
            }

            if (type == typeof(JsonElement))
            {
                return JsonSerializer.SerializeToElement(new { sample = SampleNumber });
            }

            if (type == typeof(TimeSpan))
            {
                return TimeSpan.FromSeconds(SampleNumber);
            }

            if (type == typeof(DateTimeOffset))
            {
                return DateTimeOffset.UnixEpoch.AddDays(SampleNumber);
            }

            if (type == typeof(DateTime))
            {
                return DateTime.UnixEpoch.AddDays(SampleNumber);
            }

            if (type == typeof(Guid))
            {
                return new Guid(SampleNumber, 0, 0, new byte[8]);
            }

            if (type.IsPrimitive || type == typeof(decimal))
            {
                return Convert.ChangeType(SampleNumber, type, System.Globalization.CultureInfo.InvariantCulture);
            }

            return CreateCollection(type, depth) ?? CreateObject(type, depth);
        }

        private static object? CreateCollection(Type type, int depth)
        {
            if (!typeof(IEnumerable).IsAssignableFrom(type))
            {
                return null;
            }

            var isEmpty = depth >= MaximumDepth;
            if (type.IsArray)
            {
                var elementType = type.GetElementType()!;
                var array = Array.CreateInstance(elementType, isEmpty ? 0 : 1);
                if (!isEmpty)
                {
                    array.SetValue(Create(elementType, depth + 1), 0);
                }

                return array;
            }

            var arguments = type.GetGenericArguments();
            if (arguments.Length == 2)
            {
                var dictionary = (IDictionary)Activator.CreateInstance(
                    typeof(Dictionary<,>).MakeGenericType(arguments))!;
                if (!isEmpty)
                {
                    dictionary.Add(Create(arguments[0], depth + 1)!, Create(arguments[1], depth + 1));
                }

                return dictionary;
            }

            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(arguments))!;
            if (!isEmpty)
            {
                list.Add(Create(arguments[0], depth + 1));
            }

            if (type.IsInstanceOfType(list))
            {
                return list;
            }

            // An immutable array has no constructor that takes its elements.
            return typeof(ImmutableArray).GetMethods()
                .Single(method => method.Name == nameof(ImmutableArray.CreateRange)
                                  && method.GetParameters().Length == 1
                                  && method.GetGenericArguments().Length == 1)
                .MakeGenericMethod(arguments)
                .Invoke(null, [list]);
        }

        private static object? CreateObject(Type type, int depth)
        {
            if (depth >= MaximumDepth && !type.IsValueType)
            {
                return null;
            }

            const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var constructors = type.GetConstructors(Instance)
                .Where(candidate => candidate.GetParameters().All(parameter => parameter.ParameterType != type))
                .ToArray();
            var constructor = constructors.FirstOrDefault(candidate =>
                                  candidate.IsDefined(typeof(JsonConstructorAttribute)))
                              ?? constructors.MaxBy(candidate => candidate.GetParameters().Length);
            var value = constructor is null
                ? RuntimeHelpers.GetUninitializedObject(type)
                : constructor.Invoke(constructor.GetParameters()
                    .Select(parameter => Create(parameter.ParameterType, depth + 1))
                    .ToArray());
            var constructed = constructor?.GetParameters()
                .Select(parameter => parameter.Name!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                         .Where(property => property.SetMethod is { IsPublic: true }
                                            && !constructed.Contains(property.Name)))
            {
                property.SetValue(value, Create(property.PropertyType, depth + 1));
            }

            return value;
        }
    }
}
