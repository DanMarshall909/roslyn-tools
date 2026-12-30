using RoslynTools.Core;
using Shouldly;
using Spectre.Console;

namespace RoslynTools.Tests.Cli;

/// <summary>
///     Renders help through the console that <c>rt</c> really uses. That console reads some text as
///     markup, so text in square brackets can crash the help or disappear from it.
/// </summary>
public sealed class CommandHelpTextTests
{
    // Wide enough that no line wraps, so a description can be compared as one string.
    private const int UnwrappedWidth = 10_000;

    [Fact]
    public async Task doctor_help_shows_the_default_value_in_square_brackets()
    {
        var help = await RenderHelpAsync("inspect", "doctor");

        help.ShouldContain("[default: ", Case.Sensitive);
    }

    [Fact]
    public async Task help_of_every_command_shows_each_option_description_as_written()
    {
        var failures = new List<string>();

        foreach (var (build, info) in App.CatalogCommands)
        {
            string[] path = info.Placement == CommandPlacement.RootOnly
                ? [info.Name]
                : [info.Category, info.Name];
            var (exitCode, help) = await RunHelpAsync(path);
            if (exitCode != 0)
            {
                failures.Add($"{info.Name}: help failed with exit code {exitCode}");
                continue;
            }

            failures.AddRange(build().Options
                .Where(option => !option.Hidden && !help.Contains(option.Description ?? "", StringComparison.Ordinal))
                .Select(option => $"{info.Name}: {option.Name} is not shown as '{option.Description}'"));
        }

        failures.ShouldBeEmpty();
    }

    [Fact]
    public async Task root_and_group_help_shows_each_command_description_as_written()
    {
        var rootHelp = await RenderHelpAsync();
        foreach (var (build, _) in App.CatalogCommands)
            rootHelp.ShouldContain(build().Description!, Case.Sensitive);

        foreach (var group in App.GroupDescriptions.Keys)
        {
            var groupHelp = await RenderHelpAsync(group);
            foreach (var (build, _) in App.CatalogCommands.Where(command => command.Info.Category == group))
                groupHelp.ShouldContain(build().Description!, Case.Sensitive);
        }
    }

    private static async Task<string> RenderHelpAsync(params string[] commandPath)
    {
        var (exitCode, help) = await RunHelpAsync(commandPath);
        exitCode.ShouldBe(0, help);
        return help;
    }

    private static async Task<(int ExitCode, string Help)> RunHelpAsync(params string[] commandPath)
    {
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(output),
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors
        });
        console.Profile.Width = UnwrappedWidth;

        using (RtConsole.UseConsole(new Rendering.SpectreRtConsole(console, console)))
        {
            var exitCode = await App.RunAsync([.. commandPath, "--help"]);
            return (exitCode, output.ToString());
        }
    }
}
