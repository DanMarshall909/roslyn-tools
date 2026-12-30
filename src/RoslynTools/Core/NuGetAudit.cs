using System.Globalization;
using System.Resources;
using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

using Project = Microsoft.Build.Evaluation.Project;

namespace RoslynTools.Core;

/// <summary>
///     Recognises the warnings about known vulnerabilities in restored packages. They depend on what has
///     been published about a package, and say nothing about what a build compiles.
///
///     Roslyn reports each warning of a load as a failure and leaves its code out. The restore result has
///     the code, so a reported text counts as an audit warning only when the restore recorded it as one.
/// </summary>
internal sealed class NuGetAudit
{
    /// <summary>The origin of these warnings in a result. A result that has diagnostics shows them.</summary>
    internal const string Origin = "nuget-audit";

    // Low, moderate, high and critical severity. NU1900 and NU1905 say that the audit itself failed.
    private static readonly HashSet<string> VulnerabilityCodes =
        new(["NU1901", "NU1902", "NU1903", "NU1904"], StringComparer.OrdinalIgnoreCase);

    private const string LoadFailureFormatName = "Msbuild_failed_when_processing_the_file_0_with_message_1";

    private static readonly ResourceManager RoslynTexts = new(
        "Microsoft.CodeAnalysis.MSBuild.WorkspaceMSBuildResources", typeof(MSBuildWorkspace).Assembly);

    private static readonly char[] CodeSeparators = [';', ',', ' ', '\t', '\r', '\n'];

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    // For each project, every message of its restore. A message without a code is not an audit warning.
    private readonly Dictionary<string, Dictionary<string, string?>> _messages = new(PathComparer);

    /// <summary>Records what the restore reported for one evaluation of a project.</summary>
    internal void Observe(Project evaluated, JsonElement restored)
    {
        if (!restored.TryGetProperty("logs", out var logs))
            return;

        var projectPath = Path.GetFullPath(evaluated.FullPath);
        if (!_messages.TryGetValue(projectPath, out var messages))
            _messages.Add(projectPath, messages = new Dictionary<string, string?>(StringComparer.Ordinal));
        foreach (var log in logs.EnumerateArray())
        {
            var message = log.GetProperty("message").GetString()!;
            var code = log.GetProperty("code").GetString()!;
            var isAuditWarning = VulnerabilityCodes.Contains(code)
                                 && log.GetProperty("level").GetString() == "Warning"
                                 && !IsError(evaluated, code);
            // One evaluation or entry that disagrees decides, because the build may then fail.
            var known = messages.TryGetValue(message, out var previous) ? previous : code;
            messages[message] = isAuditWarning && known == code ? code : null;
        }
    }

    /// <summary>Gives the code, project and text when this is a warning about a vulnerability in a package.</summary>
    internal (string Code, string ProjectPath, string Message)? Find(WorkspaceDiagnostic diagnostic)
    {
        if (_messages.Count == 0 || ReadLoadFailureFormat() is not { } format)
            return null;

        foreach (var (projectPath, messages) in _messages)
        {
            foreach (var (message, code) in messages)
            {
                // The whole text must match, because another message can end with the same words.
                // Windows may give the path in another case, but never the message.
                if (code is not null
                    && diagnostic.Message.Contains(message, StringComparison.Ordinal)
                    && PathComparer.Equals(
                        diagnostic.Message,
                        string.Format(CultureInfo.CurrentCulture, format, projectPath, message)))
                    return (code, projectPath, message);
            }
        }

        return null;
    }

    // Roslyn translates its text, so the format comes from its own resources. Without it nothing matches.
    private static string? ReadLoadFailureFormat()
    {
        try
        {
            return RoslynTexts.GetString(LoadFailureFormatName, CultureInfo.CurrentUICulture);
        }
        catch (MissingManifestResourceException)
        {
            return null;
        }
    }

    // The last restore may be older than these properties, so its recorded level is not enough.
    private static bool IsError(Project evaluated, string code)
    {
        return Lists("WarningsAsErrors") || Lists("MSBuildWarningsAsErrors")
               || ((IsTrue("TreatWarningsAsErrors") || IsTrue("MSBuildTreatWarningsAsErrors"))
                   && !Lists("WarningsNotAsErrors") && !Lists("MSBuildWarningsNotAsErrors"));

        bool IsTrue(string property) =>
            evaluated.GetPropertyValue(property).Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

        bool Lists(string property) => evaluated.GetPropertyValue(property)
            .Split(CodeSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Contains(code, StringComparer.OrdinalIgnoreCase);
    }
}
