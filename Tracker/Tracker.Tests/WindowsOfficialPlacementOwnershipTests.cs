using System.Text.Json;
using Aspire.Hosting;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracker.Tests;

public sealed class WindowsOfficialPlacementOwnershipTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("duplicate_service")]
    [InlineData("stopped")]
    [InlineData("replaced")]
    [InlineData("service")]
    [InlineData("label")]
    [InlineData("image")]
    [InlineData("namespace")]
    [InlineData("engine")]
    [InlineData("cancelled")]
    public async Task OfficialPlacementRequiresACompleteBatchedOwnershipCheck(string scenario)
    {
        var stack = new ComposeSimulationStack("duck-match", "fixture.yml", "fake-docker", "desktop-linux",
            windowsMatchEngineId: "A");
        const string transferService = "development-udp-transfer";
        string[] services = [ComposeSimulationStack.OwnerServiceName, "simulator", "game-controller", transferService];
        var images = services.Select(service => new WindowsMatchRunningImageEvidence(service, $"id-{service}",
            null, null, null, null, false, $"image-{service}", null, "verified", null)).ToArray();
        var containers = images.Reverse().Select(image => new
        {
            Id = scenario == "duplicate" && image.Service == "simulator" ? images[0].ContainerId : image.ContainerId,
            Image = scenario == "image" && image.Service == "simulator" ? "foreign" : image.RuntimeImage,
            State = new { Running = scenario != "stopped" || image.Service != "simulator" },
            Config = new
            {
                Labels = new Dictionary<string, string>
                {
                    [DockerContainerSpec.OwnerLabel] = DockerContainerSpec.OwnerValue,
                    [DockerContainerSpec.StackLabel] = stack.StackId,
                    [DockerContainerSpec.RunLabel] = scenario == "label" ? "foreign" : stack.RunId,
                    ["com.docker.compose.project"] = stack.ProjectName,
                    ["com.docker.compose.service"] = scenario == "service" ? "foreign" : image.Service,
                    ["com.docker.compose.oneoff"] = "False",
                },
            },
        }).ToArray();
        using var cancellation = new CancellationTokenSource();
        var engineReads = 0;
        var runner = new OwnershipRunner(args =>
        {
            Assert.Equal(new[] { "--context", "desktop-linux" }, args.Take(2));
            switch (args[2..])
            {
                case ["context", "inspect", "--format", _, "desktop-linux"]:
                    return "npipe:////./pipe/dockerDesktopLinuxEngine";
                case ["info", "--format", _]:
                    engineReads++;
                    if (scenario == "cancelled" && engineReads == 2)
                        cancellation.Cancel();
                    return $"{(scenario == "engine" && engineReads == 2 ? "B" : "A")}|linux|amd64|29.1.0|Docker Desktop";
                case ["ps", "--all", "--no-trunc", "--filter", var filter,
                    "--filter", var projectFilter, "--format", var format]:
                    Assert.Equal($"label={DockerContainerSpec.RunLabel}={stack.RunId}", filter);
                    Assert.Equal($"label=com.docker.compose.project={stack.ProjectName}", projectFilter);
                    Assert.Equal("{{.ID}}|{{.Label \"com.docker.compose.project\"}}|{{.Label \"com.docker.compose.service\"}}|{{.Label \"com.docker.compose.oneoff\"}}", format);
                    var rows = images.Reverse()
                        .Where(image => scenario != "missing" || image.Service != "simulator")
                        .Select(image => $"{(scenario == "replaced" && image.Service == "simulator" ? "replacement" : image.ContainerId)}|{stack.ProjectName}|{image.Service}|False")
                        .Append($"unrelated-crane|{stack.ProjectName}|crane|False")
                        .Append($"unrelated-crane-replica|{stack.ProjectName}|crane|False")
                        .Append("non-compose-diagnostic||simulator|False")
                        .ToList();
                    if (scenario == "duplicate_service") rows.Add($"second-simulator|{stack.ProjectName}|simulator|False");
                    return string.Join('\n', rows);
                case ["inspect", "--type", "container", .. var ids]:
                    Assert.Equal(images.Select(image => image.ContainerId), ids);
                    return JsonSerializer.Serialize(scenario == "missing" ? containers.Skip(1) : containers.AsEnumerable());
                case ["exec", var id, "readlink", "/proc/self/ns/net"]:
                    return scenario == "namespace" && id == "id-simulator" ? "net:[2]" : "net:[1]";
                default:
                    throw new NotSupportedException();
            }
        });

        Task<string> Verify() => WindowsDevelopmentMatch.VerifyOfficialPlacementTargetAsync(stack, runner, images, cancellation.Token);
        if (scenario == "valid")
        {
            Assert.Equal($"id-{transferService}", await Verify());
            Assert.Equal(10, runner.Calls);
            Assert.Equal(2, engineReads);
        }
        else
        {
            const string half = "NORMAL_FIRST_HALF";
            var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 3,
                "Crane", Referee.Types.Stage.NormalFirstHalf, 210, BlueTeamName: "TIGERs",
                SourceIdentifier: "gc") { OfficialPlacementEventId = "out-1" };
            var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
                GameControllerMatchPhase.BallPlacement, Stage: half, NextCommand: "DIRECT",
                BlueTeamName: "TIGERs", YellowTeamName: "Crane");
            var sample = new RefereeLifecycleObservation(1, udp, "BallPlacement", "BallPlacement", api.Stage, null, api);
            var placement = new WindowsOfficialOutPlacement(udp, _ => Verify(),
                _ => throw new NotSupportedException("Rejected ownership must not reach the GC recheck."),
                (_, _) => throw new NotSupportedException("Rejected ownership must not reach the UDP recheck."),
                (_, _, _) => throw new NotSupportedException("Rejected ownership must not send."),
                stack.RunId, NullLogger.Instance, new WindowsMatchMcapArchiveEvidence());

            Task Observe() => placement.ObserveAsync(sample, cancellation.Token);
            if (scenario == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Observe);
            else
                await Assert.ThrowsAsync<InvalidOperationException>(Observe);
        }
    }

    [Theory]
    [InlineData("stopped_oneoff_same_project", true)]
    [InlineData("same_service_other_project", true)]
    [InlineData("same_run_noncompose_without_project", true)]
    [InlineData("duplicate_regular_service", false)]
    [InlineData("missing_required_service", false)]
    [InlineData("missing_oneoff_label", false)]
    [InlineData("missing_service_label", false)]
    [InlineData("inspect_oneoff", false)]
    [InlineData("inspect_malformed_oneoff", false)]
    public async Task BatchedOwnershipSnapshotMatchesComposeServiceContainersOnly(
        string scenario, bool expectedSuccess)
    {
        var stack = new ComposeSimulationStack("duck-match", "fixture.yml", "fake-docker", "desktop-linux",
            windowsMatchEngineId: "A");
        const string transferService = "development-udp-transfer";
        string[] services = [ComposeSimulationStack.OwnerServiceName, "simulator", "game-controller", transferService];
        var images = services.Select(service => new WindowsMatchRunningImageEvidence(service, $"id-{service}",
            null, null, null, null, false, $"image-{service}", null, "verified", null)).ToArray();
        var containers = images.Reverse().Select(image => new
        {
            Id = image.ContainerId,
            Image = image.RuntimeImage,
            State = new { Running = true },
            Config = new
            {
                Labels = new Dictionary<string, string>
                {
                    [DockerContainerSpec.OwnerLabel] = DockerContainerSpec.OwnerValue,
                    [DockerContainerSpec.StackLabel] = stack.StackId,
                    [DockerContainerSpec.RunLabel] = stack.RunId,
                    ["com.docker.compose.project"] = stack.ProjectName,
                    ["com.docker.compose.service"] = image.Service,
                    ["com.docker.compose.oneoff"] =
                        scenario == "inspect_oneoff" && image.Service == "simulator" ? "True" :
                        scenario == "inspect_malformed_oneoff" && image.Service == "simulator" ? "unknown" : "False",
                },
            },
        }).ToArray();

        var runner = new OwnershipRunner(args =>
        {
            Assert.Equal(new[] { "--context", "desktop-linux" }, args.Take(2));
            switch (args[2..])
            {
                case ["context", "inspect", "--format", _, "desktop-linux"]:
                    return "npipe:////./pipe/dockerDesktopLinuxEngine";
                case ["info", "--format", _]:
                    return "A|linux|amd64|29.1.0|Docker Desktop";
                case ["ps", "--all", "--no-trunc", "--filter", var filter,
                    "--filter", var projectFilter, "--format", var format]:
                    Assert.Equal($"label={DockerContainerSpec.RunLabel}={stack.RunId}", filter);
                    Assert.Equal($"label=com.docker.compose.project={stack.ProjectName}", projectFilter);
                    Assert.Equal("{{.ID}}|{{.Label \"com.docker.compose.project\"}}|{{.Label \"com.docker.compose.service\"}}|{{.Label \"com.docker.compose.oneoff\"}}", format);
                    var rows = images.Reverse()
                        .Where(image => scenario != "missing_required_service" || image.Service != "simulator")
                        .Select(image => $"{image.ContainerId}|{stack.ProjectName}|{image.Service}|False")
                        .ToList();
                    if (scenario == "stopped_oneoff_same_project")
                        rows.Add($"stopped-oneoff|{stack.ProjectName}|simulator|True");
                    if (scenario == "same_service_other_project")
                        rows.Add("foreign-project|other-project|simulator|False");
                    if (scenario == "same_run_noncompose_without_project")
                        rows.Add("non-compose-diagnostic||simulator|False");
                    if (scenario == "duplicate_regular_service")
                        rows.Add($"second-real-simulator|{stack.ProjectName}|simulator|False");
                    if (scenario == "missing_oneoff_label")
                        rows.Add($"broken-oneoff|{stack.ProjectName}|simulator|");
                    if (scenario == "missing_service_label")
                        rows.Add($"broken-service|{stack.ProjectName}||False");
                    return string.Join('\n', rows);
                case ["inspect", "--type", "container", .. var ids]:
                    Assert.Equal(images.Select(image => image.ContainerId), ids);
                    return JsonSerializer.Serialize(containers.AsEnumerable());
                case ["exec", _, "readlink", "/proc/self/ns/net"]:
                    return "net:[1]";
                default:
                    throw new NotSupportedException();
            }
        });

        Task<string> Verify() => WindowsDevelopmentMatch.VerifyOfficialPlacementTargetAsync(stack, runner, images, CancellationToken.None);

        if (expectedSuccess)
        {
            Assert.Equal($"id-{transferService}", await Verify());
            Assert.Equal(10, runner.Calls);
        }
        else
        {
            await Assert.ThrowsAnyAsync<InvalidOperationException>(Verify);
        }
    }

    private sealed class OwnershipRunner(Func<string[], string> run) : IComposeCommandRunner
    {
        public int Calls { get; private set; }

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ComposeCommandResult(0, run(arguments.ToArray()), ""));
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

}
