using System.Text.Json;

namespace Tracker.Tests;

/// <summary>Windows の試合で検証済みの Docker 接続先だけを使う条件を検証します。</summary>
public sealed class WindowsMatchDockerSessionTests
{
    private const string Endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
    private const string DesktopEngine = "local-id|linux|x86_64|29.1.0|Docker Desktop";

    /// <summary>コンテキスト・接続先・エンジン情報のいずれかが不適切なら、エンジンを変更する操作を一度も行わないことを確認します。</summary>
    [Theory]
    [InlineData("remote", Endpoint, DesktopEngine)]
    [InlineData("desktop-linux", "tcp://other-engine:2375", DesktopEngine)]
    [InlineData("desktop-linux", "", DesktopEngine)]
    [InlineData("desktop-linux", Endpoint, "local-id|windows|amd64|29.1.0|Docker Desktop")]
    [InlineData("desktop-linux", Endpoint, "local-id|linux|arm64|29.1.0|Docker Desktop")]
    [InlineData("desktop-linux", Endpoint, "remote-id|linux|x86_64|29.1.0|Ubuntu")]
    [InlineData("desktop-linux", Endpoint, "|linux|x86_64|29.1.0|Docker Desktop")]
    [InlineData("desktop-linux", Endpoint, "")]
    public async Task InvalidTargetNeverReceivesEngineMutations(string context, string endpoint, string engine)
    {
        var docker = new FakeDocker { ActiveContext = context, SharedEndpoint = endpoint, Engine = engine };
        await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAndPullAsync(docker));

        Assert.Empty(docker.EngineWrites);
    }

    /// <summary>最初のイメージ取得後にエンジン ID が変わると、次の取得とセッションの再検証が失敗することを確認します。</summary>
    [Fact]
    public async Task EngineChangeAfterFirstPullBlocksFurtherPullsAndStartup()
    {
        var docker = new FakeDocker();
        var session = await PrepareAndPullAsync(docker);
        docker.Engine = DesktopEngine.Replace("local-id", "replacement-id", StringComparison.Ordinal);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RunAsync(Launcher.BuildWindowsMatchPullCommands(Launcher.Options.Parse(["--play-match"])).Skip(1).First()));
        await Assert.ThrowsAsync<InvalidOperationException>(session.VerifyAsync);
        Assert.Equal(new[] { "pull" }, docker.EngineWrites);
    }

    /// <summary>確認済みの接続設定を AppHost に渡し、復旧時にエンジンまたは専用の接続先が変わると削除操作を行わないことを確認します。</summary>
    [Theory]
    [InlineData("unchanged")]
    [InlineData("engine-changes-after-ownership-check")]
    [InlineData("private-endpoint-changes")]
    public async Task PullHandoffAndOwnedRecoveryUseTheVerifiedSession(string scenario)
    {
        var docker = new FakeDocker();
        var session = await PrepareAndPullAsync(docker);
        // A global context change can't redirect the AppHost or fallback cleanup.
        docker.ActiveContext = "remote";
        docker.SharedEndpoint = "tcp://other-engine:2375";
        await session.VerifyAsync();
        var environment = new Dictionary<string, string?>
        {
            ["DOCKER_HOST"] = docker.SharedEndpoint,
            ["DOCKER_DEFAULT_PLATFORM"] = "linux/arm64",
        };
        session.ConfigureAppHost(environment);
        Assert.Equal("private-config", environment["DOCKER_CONFIG"]);
        Assert.Equal("desktop-linux", environment["DOCKER_CONTEXT"]);
        Assert.Equal(environment["DOCKER_CONTEXT"], environment["Testing__IdentityControl__DockerContext"]);
        Assert.Equal("local-id", environment["Testing__IdentityControl__ExpectedEngineId"]);
        Assert.Null(environment["DOCKER_HOST"]);
        Assert.Null(environment["BUILDX_BUILDER"]);
        Assert.Equal("linux/amd64", environment["DOCKER_DEFAULT_PLATFORM"]);

        var lockPath = Path.GetTempFileName();
        try
        {
            docker.SwitchEngineAfterInspect = scenario == "engine-changes-after-ownership-check";
            if (scenario == "private-endpoint-changes")
                docker.PrivateEndpoint = "tcp://other-engine:2375";
            var recover = Launcher.CreateFailureCleanup(false,
                () => Launcher.StopPersistentAsync(docker.StackId, lockPath, session.RunAsync))!;

            if (scenario == "unchanged")
            {
                await recover();
                Assert.Equal(new[] { "pull", "rm" }, docker.EngineWrites);
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(recover);
                Assert.Equal(new[] { "pull" }, docker.EngineWrites);
            }
        }
        finally { File.Delete(lockPath); }
    }

    private static async Task<Launcher.WindowsMatchDockerSession> PrepareAndPullAsync(FakeDocker docker)
    {
        var session = await Launcher.WindowsMatchDockerSession.PrepareAsync("private-config", docker.CaptureAsync);
        var pull = Launcher.BuildWindowsMatchPullCommands(Launcher.Options.Parse(["--play-match"])).First();
        Assert.Equal(0, (await session.RunAsync(pull)).ExitCode);
        return session;
    }

    private sealed class FakeDocker
    {
        internal string ActiveContext { get; set; } = "desktop-linux";
        internal string SharedEndpoint { get; set; } = Endpoint;
        internal string PrivateEndpoint { get; set; } = Endpoint;
        internal string Engine { get; set; } = DesktopEngine;
        internal bool SwitchEngineAfterInspect { get; set; }
        internal List<string> EngineWrites { get; } = [];
        internal string StackId { get; } = $"test-{Guid.NewGuid():N}";
        private bool removed;

        internal Task<(int, string, string)> CaptureAsync(string[] args, IReadOnlyDictionary<string, string?>? environment)
        {
            if (environment is null)
            {
                return args switch
                {
                    ["context", "show"] => Success(ActiveContext),
                    ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}", "desktop-linux"] => Success(SharedEndpoint),
                    _ => throw new NotSupportedException($"Unexpected shared Docker command: {string.Join(' ', args)}")
                };
            }

            Assert.Equal("private-config", environment["DOCKER_CONFIG"]);
            Assert.Null(environment["DOCKER_HOST"]);
            if (args is ["context", "create", "desktop-linux", "--docker", var host])
            {
                Assert.Null(environment["DOCKER_CONTEXT"]);
                Assert.Equal($"host={Endpoint}", host);
                return Success();
            }

            Assert.Equal("desktop-linux", environment["DOCKER_CONTEXT"]);
            Assert.Equal(new[] { "--context", "desktop-linux" }, args[..2]);
            switch (args[2..])
            {
                case ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}", "desktop-linux"]:
                    return Success(PrivateEndpoint);
                case ["info", "--format", _]:
                    return Success(Engine);
                case ["pull", "--platform", "linux/amd64", _]:
                    VerifyWriteTarget();
                    EngineWrites.Add("pull");
                    return Success();
                case ["ps", "-aq", "--no-trunc", "--filter", var stack, "--filter", var run]:
                    Assert.Equal($"label=duck.aspire.stack={StackId}", stack);
                    Assert.Equal($"label=duck.aspire.run={StackId}", run);
                    return Success(removed ? "" : "owned-id");
                case ["inspect", "--format", "{{json .Config.Labels}}", "owned-id"]:
                    if (SwitchEngineAfterInspect)
                        Engine = DesktopEngine.Replace("local-id", "replacement-id", StringComparison.Ordinal);
                    return Success(JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["duck.aspire.owner"] = "duck-apphost",
                        ["duck.aspire.stack"] = StackId,
                        ["duck.aspire.run"] = StackId,
                        ["duck.aspire.resource"] = "owned-test-resource"
                    }));
                case ["rm", "-f", "owned-id"]:
                    VerifyWriteTarget();
                    EngineWrites.Add("rm");
                    removed = true;
                    return Success();
                default:
                    throw new NotSupportedException($"Unexpected Docker command: {string.Join(' ', args)}");
            }
        }

        private void VerifyWriteTarget()
        {
            Assert.Equal(Endpoint, PrivateEndpoint);
            Assert.Equal(DesktopEngine, Engine);
        }

        private static Task<(int, string, string)> Success(string output = "") => Task.FromResult((0, output, ""));
    }
}
