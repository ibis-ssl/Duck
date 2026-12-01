using Duck.Testing.AppHost;

namespace Tracker.Tests;

public sealed class FixedInputPreparationTests
{
    private const string FixedTransferDockerfile =
        "FROM mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3\n" +
        "WORKDIR /app\n" +
        "COPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json ./\n" +
        "ENTRYPOINT [\"dotnet\", \"Duck.Testing.DevelopmentUdpTransfer.dll\"]\n";

    [Fact]
    public void PrepareMissingRequiresExplicitMatch()
    {
        Assert.False(Launcher.Options.Parse(["--play-match"]).PrepareMissing);
        Assert.True(Launcher.Options.Parse(["--play-match", "--prepare-missing"]).PrepareMissing);
        Assert.Equal(45, Launcher.Options.Parse(["--play-match", "--prepare-missing"]).HalfSeconds);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--prepare-missing"]));
    }

    private static readonly Launcher.ProtoPreparationTarget MissingProto = new("gc", "fixed-commit",
        "https://github.com/RoboCup-SSL/ssl-game-controller", "store/gc", "worktree/gc");

    [Theory]
    [InlineData(false, "NO", "declined", 1)]
    [InlineData(false, null, "ended", 1)]
    [InlineData(true, "OK", "interactive terminal", 0)]
    public async Task RefusalEofAndRedirectedInputStopBeforeWriting(bool redirected, string? answer, string reason, int expectedReads)
    {
        var runner = new FixedImageRunner(false, false, false);
        var output = new List<string>();
        var reads = 0;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            async () => new([MissingProto], await FixedMatchDocker.InspectAsync(runner.Run)),
            _ => throw new Exception("Proto placement must not run"),
            _ => throw new Exception("Docker acquisition must not run"),
            () => redirected, () => { reads++; return answer; }, output.Add));

        Assert.Contains(reason, failure.Message);
        Assert.Contains("--play-match --prepare-missing", failure.Message);
        Assert.Equal(expectedReads, reads);
        Assert.Contains(output, line => line.Contains(MissingProto.Url) && line.Contains(MissingProto.Commit) &&
            line.Contains(MissingProto.ObjectStorePath) && line.Contains(MissingProto.WorkingCopyPath));
        Assert.Contains(output, line => line.Contains(FixedMatchDocker.FixedImages[0].PinnedReference) &&
            line.Contains("linux/amd64") && line.Contains("desktop-linux (engine-id)"));
        Assert.Empty(runner.Pulls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChangedPlansRequireFreshApprovalBeforeWriting(bool protoChanged, bool dockerChanged)
    {
        var runner = new FixedImageRunner(false, false, false);
        var initial = new Launcher.MatchPreparationPlan([MissingProto], await FixedMatchDocker.InspectAsync(runner.Run));
        var nextProto = protoChanged ? MissingProto with { ObjectStorePath = "store/changed" } : MissingProto;
        var nextImage = FixedMatchDocker.FixedImages[dockerChanged ? 1 : 0];
        var revised = new Launcher.MatchPreparationPlan([nextProto], initial.Docker with { Missing = [nextImage] });
        var inspections = 0;
        var prompts = 0;
        var writes = new List<string>();
        var output = new List<string>();

        await Launcher.PrepareMatchInputsAsync(() => Task.FromResult(inspections++ == 0 ? initial : revised),
            targets => { writes.Add(Assert.Single(targets).ObjectStorePath); return Task.CompletedTask; },
            docker => { writes.Add(Assert.Single(docker.Missing).Service); return Task.CompletedTask; },
            () => false, () =>
            {
                Assert.Empty(writes);
                prompts++;
                return "OK";
            }, output.Add);

        Assert.Equal(2, prompts);
        Assert.Equal(3, inspections);
        Assert.Contains(output, line => line.Contains(nextProto.ObjectStorePath));
        Assert.Contains(output, line => line.Contains(nextImage.PinnedReference));
        Assert.Equal(new[] { nextProto.ObjectStorePath, nextImage.Service }, writes);
    }

    [Fact]
    public async Task CompleteInputsSkipConfirmationAndAcquisition()
    {
        var runner = new FixedImageRunner(false, false, false, allPresent: true);
        await Launcher.PrepareMatchInputsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
            _ => throw new Exception("Proto placement must not run"),
            _ => throw new Exception("Docker acquisition must not run"),
            () => throw new Exception("Terminal check must not run"),
            () => throw new Exception("Prompt must not run"), _ => throw new Exception("No plan to show"));
        Assert.Empty(runner.Pulls);
    }

    [Fact]
    public void FixedEvidenceRequiresRepositoryPlatformAndSelectedManifest()
    {
        var image = FixedMatchDocker.FixedImages[0];
        var actual = new FixedMatchDocker.ImageEvidence(image.Service, image.Reference, "default-id", "linux/amd64",
            [image.PinnedReference], image.PlatformDigest, "platform-id");
        FixedMatchDocker.VerifyFixedImage(image, actual);
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { Platform = "linux/arm64" }));
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { PlatformDigest = null }));
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { PlatformDigest = "sha256:other" }));
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { RepoDigests = ["other/repo@" + image.PinnedReference.Split('@')[1]] }));
    }

    [Fact]
    public void RegistryPreparationRejectsInsecureOrMirroredSources()
    {
        FixedMatchDocker.VerifyOfficialRegistryConfiguration("""{"Mirrors":null,"IndexConfigs":{},"InsecureRegistryCIDRs":null}""");
        FixedMatchDocker.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":[],"IndexConfigs":{"docker.io":{"Secure":true}},"InsecureRegistryCIDRs":["127.0.0.0/8","::1/128"]}
            """);
        Assert.Throws<InvalidOperationException>(() => FixedMatchDocker.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":["https://example.invalid"],"IndexConfigs":{},"InsecureRegistryCIDRs":[]}
            """));
        Assert.Throws<InvalidOperationException>(() => FixedMatchDocker.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":[],"IndexConfigs":{"ghcr.io":{"Secure":false}},"InsecureRegistryCIDRs":[]}
            """));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task PreflightUsesOnlyPinnedMissingReferenceAndStopsOnMismatchOrFailure(bool mismatch, bool pullFailure, bool wrongDefaultPlatform = false)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-preflight-");
        try
        {
            var stack = new ComposeSimulationStack("fixed-preflight", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var fixedImage in FixedMatchDocker.FixedImages.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, fixedImage.Service, fixedImage.Service, fixedImage.Reference,
                    isOwner: fixedImage.Service == "cm4-sim");
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: temporary.FullName);

            var runner = new FixedImageRunner(mismatch, pullFailure, wrongDefaultPlatform);
            async Task Prepare() => await Launcher.PrepareMatchInputsAsync(
                async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
                _ => Task.CompletedTask, plan => FixedMatchDocker.AcquireAsync(runner.Run, plan),
                () => false, () => { Assert.Empty(runner.Pulls); return "OK"; }, _ => { });
            if (mismatch || pullFailure || wrongDefaultPlatform)
            {
                await Assert.ThrowsAnyAsync<Exception>(Prepare);
                Assert.Equal(pullFailure ? 1 : 0, runner.Pulls.Count);
                return;
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsDevelopmentMatchInputs.ReadImagesAsync(stack,
                "engine-id", runner, CancellationToken.None, prepareMissing: true));
            Assert.Empty(runner.Pulls);
            await Prepare();
            var result = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing: true);
            var absent = FixedMatchDocker.FixedImages.Single(image => image.Service == "simulator");
            Assert.Equal(absent.PinnedReference, Assert.Single(runner.Pulls));
            Assert.Equal(absent.PinnedReference, stack.Services.Single(service => service.ServiceName == "simulator").Image);
            Assert.Equal(5, result.Images.Count);
            Assert.All(stack.Services, service => Assert.Equal("linux/amd64", service.Platform));
            Assert.All(result.Images, image => Assert.Contains("@sha256:", image.Reference));
            Assert.Contains("platform:", stack.RenderYaml());
            Assert.False(stack.PullMissingImages);
            await File.AppendAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), "# changed after inspection\n");
            Assert.Throws<InvalidDataException>(() => stack.RenderYaml());
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("RUN echo changed\n")]
    [InlineData("FROM mcr.microsoft.com/dotnet/runtime:latest\n")]
    [InlineData("# modified byte\n")]
    public async Task PreparedModeRejectsChangedPublishedDockerfileBeforePull(string appended)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-recipe-");
        try
        {
            var stack = new ComposeSimulationStack("fixed-recipe", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var fixedImage in FixedMatchDocker.FixedImages.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, fixedImage.Service, fixedImage.Service, fixedImage.Reference,
                    isOwner: fixedImage.Service == "cm4-sim");
            var path = Path.Combine(temporary.FullName, "Dockerfile");
            await File.WriteAllTextAsync(path, FixedTransferDockerfile + appended);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: temporary.FullName);
            var runner = new FixedImageRunner(false, false, false, allPresent: true);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner, CancellationToken.None, prepareMissing: true));
            Assert.Contains("Dockerfile differs", error.Message);
            Assert.Empty(runner.Pulls);
            // The no-opt-in path retains its existing first-FROM preflight.
            var ordinary = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner, CancellationToken.None);
            Assert.Equal(5, ordinary.Images.Count);
            Assert.All(stack.Services, service => Assert.Null(service.Platform));
            Assert.Empty(runner.Pulls);
            Assert.DoesNotContain("platform:", stack.RenderYaml());
        }
        finally { temporary.Delete(recursive: true); }
    }

    private sealed class FixedImageRunner(bool mismatch, bool pullFailure, bool wrongDefaultPlatform, bool allPresent = false) : IComposeCommandRunner
    {
        public List<string> Pulls { get; } = [];
        public async Task<(int, string, string)> Run(string[] args)
        {
            var result = await RunAsync("mock", ["--context", FixedMatchDocker.DockerContext, .. args], CancellationToken.None);
            return (result.ExitCode, result.StandardOutput, result.StandardError);
        }

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            ComposeCommandResult Result(int exit, string output = "", string error = "") => new(exit, output, error);
            var reference = arguments[^1];
            if (arguments.Contains("info"))
                return Task.FromResult(reference.Contains("RegistryConfig")
                    ? Result(0, """{"Mirrors":[],"IndexConfigs":{},"InsecureRegistryCIDRs":["127.0.0.0/8"]}""")
                    : Result(0, "engine-id|linux|amd64|29.9.1|Docker Desktop"));
            if (arguments.Contains("pull"))
            {
                Pulls.Add(reference);
                return Task.FromResult(pullFailure ? Result(1, error: "synthetic failure") : Result(0));
            }
            var image = FixedMatchDocker.FixedImages.Single(item => item.Reference == reference || item.PinnedReference == reference);
            if (!allPresent && image.Service == "simulator" && !Pulls.Contains(reference))
                return Task.FromResult(Result(1, error: $"Error response from daemon: No such image: {reference}"));
            var digest = mismatch && image.Service == "crane" ? "sha256:other" : image.PlatformDigest;
            return Task.FromResult(Result(0, System.Text.Json.JsonSerializer.Serialize(new
            {
                Id = "image-id",
                RepoDigests = new[] { image.PinnedReference },
                Os = "linux",
                Architecture = wrongDefaultPlatform && image.Service == "crane" && !arguments.Contains("--platform") ? "arm64" : "amd64",
                Descriptor = new { digest }
            })));
        }
        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtoPreflightRejectsModifiedSourceOrExistingFileBeforeFetch(bool wrongSource)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-proto-guard-");
        try
        {
            var root = temporary.FullName;
            async Task Git(params string[] arguments)
            {
                var info = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false };
                foreach (var argument in arguments) info.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(info)!;
                await process.WaitForExitAsync();
                Assert.Equal(0, process.ExitCode);
            }
            await Git("init", "--quiet");
            const string gc = "SslProto/src/external/ssl-game-controller";
            const string sim = "SslProto/src/external/ssl-simulation-protocol";
            var source = wrongSource ? "https://example.invalid/wrong" : "https://github.com/RoboCup-SSL/ssl-game-controller";
            await File.WriteAllTextAsync(Path.Combine(root, ".gitmodules"),
                $"[submodule \"{gc}\"]\n\tpath = {gc}\n\turl = {source}\n[submodule \"{sim}\"]\n\tpath = {sim}\n\turl = https://github.com/RoboCup-SSL/ssl-simulation-protocol\n");
            await Git("add", ".gitmodules");
            await Git("update-index", "--add", "--cacheinfo", $"160000,9b0765fe7a07a55124f6ee957d4559348462d227,{gc}");
            await Git("update-index", "--add", "--cacheinfo", $"160000,1e719a8d410cc84847ec69104da44fed13738291,{sim}");
            await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "--quiet", "-m", "fixture");
            var existing = Path.Combine(root, gc, "user-file");
            Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
            await File.WriteAllTextAsync(existing, "preserve");
            var fetches = 0;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Launcher.PrepareAndValidateProtoSubmodulesAsync(root, prepareMissing: true,
                    fetchMissing: (_, _, _) => { fetches++; throw new IOException("unexpected fetch"); }));
            Assert.Contains(wrongSource ? "Unexpected official Proto URL" : "Existing Proto data", error.Message);
            Assert.Equal(0, fetches);
            Assert.Equal("preserve", await File.ReadAllTextAsync(existing));
        }
        finally { temporary.Delete(recursive: true); }
    }

}
