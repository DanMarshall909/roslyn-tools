using System.Text;
using System.Text.Json;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Mcp.Tools;
using Shouldly;

namespace RoslynTools.Tests.Mcp.Handlers;

// An MCP client drops a stdio server whose reply is too large (Claude Code: 16 MB), so a workspace
// envelope over the command's output limit is sent as the compact evidence summary.
public sealed class McpResponseSizeLimitTests
{
    private const int InputCount = 40;
    private const int DiagnosticCount = 40;
    private const int UnlimitedBytes = int.MaxValue;
    private const int TinyLimitBytes = 1;

    [Fact]
    public void envelope_within_the_output_limit_keeps_full_evidence()
    {
        var json = Serialize(UnlimitedBytes, fullEvidence: false);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("schemaVersion").GetString().ShouldBe("rt.result.v1");
        root.GetProperty("workspace").GetProperty("inputs").GetArrayLength().ShouldBe(InputCount);
        root.GetProperty("diagnostics").GetArrayLength().ShouldBe(DiagnosticCount);
    }

    [Fact]
    public void envelope_over_the_output_limit_is_compacted()
    {
        var full = Serialize(UnlimitedBytes, fullEvidence: false);
        var json = Serialize(TinyLimitBytes, fullEvidence: false);

        Encoding.UTF8.GetByteCount(json).ShouldBeLessThan(Encoding.UTF8.GetByteCount(full));
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("schemaVersion").GetString().ShouldBe("rt.result.v2");
        var summary = root.GetProperty("workspace").GetProperty("evidenceSummary");
        summary.GetProperty("totalInputs").GetInt32().ShouldBe(InputCount);
        summary.GetProperty("totalDiagnostics").GetInt32().ShouldBe(DiagnosticCount);
    }

    [Fact]
    public void explicit_full_evidence_is_never_compacted()
    {
        var json = Serialize(TinyLimitBytes, fullEvidence: true);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("schemaVersion").GetString().ShouldBe("rt.result.v1");
        root.GetProperty("workspace").GetProperty("inputs").GetArrayLength().ShouldBe(InputCount);
    }

    [Fact]
    public void value_without_workspace_evidence_is_returned_whole()
    {
        var json = McpCommandAdapter.SerializeWithinLimit(new { Name = "Order" }, TinyLimitBytes);

        JsonDocument.Parse(json).RootElement.GetProperty("name").GetString().ShouldBe("Order");
    }

    private static string Serialize(int maximumOutputBytes, bool fullEvidence)
    {
        var previous = RtContext.FullWorkspaceEvidence;
        try
        {
            RtContext.FullWorkspaceEvidence = fullEvidence;
            return McpCommandAdapter.SerializeWithinLimit(Envelope(), maximumOutputBytes);
        }
        finally
        {
            RtContext.FullWorkspaceEvidence = previous;
        }
    }

    private static RtResultEnvelope<string> Envelope()
    {
        var inputs = Enumerable.Range(0, InputCount)
            .Select(index => new RtWorkspaceInput(
                $"source-document:{index}",
                "source-document",
                "Loaded",
                true,
                "/repo/Project.csproj",
                $"/repo/src/Document{index}.cs"))
            .ToArray();
        var diagnostics = Enumerable.Range(0, DiagnosticCount)
            .Select(index => new RtStructuredDiagnostic(
                "CS8019",
                "Hidden",
                "Unnecessary using directive.",
                new Dictionary<string, string>
                {
                    ["origin"] = "compiler",
                    ["completenessImpact"] = "None"
                }))
            .ToArray();
        return new RtResultEnvelope<string>(
            "rt.result.v1",
            "outline",
            "Complete",
            new RtSourceIdentity("/repo", "/repo/Project.slnx", "revision"),
            new RtWorkspaceProvenance(
                "Complete",
                1,
                diagnostics.Select(diagnostic => diagnostic.Message).ToArray(),
                inputs,
                ["/repo/Project.csproj"],
                [],
                "test-compiler",
                "test-policy"),
            "Order",
            new RtConfidence("High", "Roslyn semantic workspace load", [], []),
            diagnostics,
            [],
            [],
            new RtResultSafety(["RepositoryRead"], false, false),
            new RtTiming(1),
            new RtPaging(1, 1, false, null));
    }
}
