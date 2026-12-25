using Microsoft.Extensions.DependencyInjection;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

public sealed class EngineAdmissionRegistrationTests
{
    [Fact]
    public void cli_takes_exclusive_ownership_of_the_engine_before_it_loads_a_workspace()
    {
        var services = new ServiceCollection();
        RoslynTools.Bootstrap.RegisterServices(services);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IWorkspaceLoadAdmission>()
            .ShouldBeOfType<ExclusiveEngineAdmission>();
    }

    [Fact]
    public async Task cli_workspace_loader_asks_for_admission_before_loading()
    {
        using var directory = new AdhocDirectory();
        var solution = Path.Combine(directory.Path, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution />");
        var services = new ServiceCollection();
        RoslynTools.Bootstrap.RegisterServices(services);
        services.AddSingleton<IWorkspaceLoadAdmission, RefusingAdmission>();
        await using var provider = services.BuildServiceProvider();
        using var trust = RepositoryTrustContext.UseExplicitTrust(directory.Path);

        var load = () => provider.GetRequiredService<IWorkspaceSessionFactory>().LoadWorkspaceAsync(solution);

        (await load.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe(RefusingAdmission.Reason);
    }

    private sealed class RefusingAdmission : IWorkspaceLoadAdmission
    {
        internal const string Reason = "refused by the test";

        public Task EnsureAdmittedAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(Reason);
    }

    private sealed class AdhocDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("rt-admission-").FullName;

        public void Dispose() => TestDirectories.DeleteRecursive(Path);
    }
}
