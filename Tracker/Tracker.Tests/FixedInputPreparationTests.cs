using System.Security.Cryptography;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>試合前の Proto と Docker イメージの準備、承認後の再点検、失敗時の復元を、模擬コマンドや一時ファイルで検証します。</summary>
public sealed class FixedInputPreparationTests
{
    private const string FixedTransferDockerfile =
        "FROM mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3\n" +
        "WORKDIR /app\n" +
        "COPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json SslProto.dll Google.Protobuf.dll ./\n" +
        "ENTRYPOINT [\"dotnet\", \"Duck.Testing.DevelopmentUdpTransfer.dll\"]\n";

    /// <summary>Docker 標準試合は --play-docker-match で選び、試合時間の上書きや Windows 診断用の準備オプションとの併用を拒むことを確認します。</summary>
    [Fact]
    public void DockerStandardMatchUsesDedicatedAliasAndDiagnosticsStaySeparate()
    {
        var defaults = Launcher.Options.Parse([]);
        Assert.False(defaults.WindowsMatchDiagnostic);
        var standardMatch = Launcher.Options.Parse(["--play-docker-match"]);
        Assert.True(standardMatch.DockerMatch);
        Assert.False(standardMatch.PlayMatch);
        Assert.False(standardMatch.HostRuntime);
        Assert.False(standardMatch.PrepareMissing);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--prepare-missing"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--half-seconds", "60"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--windows-match-diagnostic"]));
        Assert.True(Launcher.Options.Parse(["--play-match", "--half-seconds", "60"]).PlayMatch);
        Assert.True(Launcher.Options.Parse(["--windows-match-diagnostic", "--prepare-missing"]).PrepareMissing);
        Assert.Equal(45, Launcher.Options.Parse(["--windows-match-diagnostic", "--prepare-missing"]).HalfSeconds);
        var automaticPreparation = Launcher.Options.Parse(["--windows-match-diagnostic", "--auto-prepare-missing"]);
        Assert.True(automaticPreparation.PrepareMissing);
        Assert.True(automaticPreparation.AutoPrepareMissing);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--auto-prepare-missing"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--auto-prepare-missing"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--prepare-missing"]));
    }

    /// <summary>Docker の設定ディレクトリを指定した場合も、名前を指定した単一のコンテキストから接続先を取り出す引数を組み立てることを確認します。</summary>
    [Fact]
    public void DockerContextEndpointInspectUsesSingleNamedContextObjectFormat()
    {
        Assert.Equal("{{.Endpoints.docker.Host}}", Launcher.DockerContextEndpointFormat);
        Assert.Equal(["context", "inspect", "--format", "{{.Endpoints.docker.Host}}", "desktop-linux"],
            Launcher.DockerContextEndpointInspectArguments("desktop-linux"));
        Assert.Equal(["--config", "trial-config", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}", "desktop-linux"],
            Launcher.DockerContextEndpointInspectArguments("desktop-linux", "trial-config"));
    }

    /// <summary>Docker の接続先に末尾の改行がない場合と、LF または CRLF が一つだけ付く場合を同じ接続先として扱うことを確認します。</summary>
    [Theory]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine", "npipe:////./pipe/dockerDesktopLinuxEngine")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\n", "npipe:////./pipe/dockerDesktopLinuxEngine")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\r\n", "npipe:////./pipe/dockerDesktopLinuxEngine")]
    public void DockerContextEndpointOutputAllowsOnlyOneTerminalLineEnding(string output, string expected)
    {
        Assert.Equal(expected, Launcher.NormalizeDockerEndpointOutput(output));
    }

    /// <summary>Docker の接続先に余分な改行、単独の CR、別の行、または先頭の空白が含まれる場合は拒むことを確認します。</summary>
    [Theory]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\n\n")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\r")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\nother-context")]
    [InlineData(" npipe:////./pipe/dockerDesktopLinuxEngine")]
    public void DockerContextEndpointOutputRejectsMultipleLinesAndMalformedValues(string output)
    {
        Assert.Throws<InvalidOperationException>(() => Launcher.NormalizeDockerEndpointOutput(output));
    }

    /// <summary>未初期化と確認できた固定 Proto の作業ツリー不足だけを許し、ほかの削除や変更があれば試合用の作業ツリーを不適格とすることを確認します。</summary>
    [Fact]
    public void MatchCleanCheckoutAllowsOnlyVerifiedUninitializedFixedProtoGitlinks()
    {
        const string modulePath = "SslProto/src/external/ssl-game-controller";
        var root = Path.Combine(Path.GetTempPath(), "duck-uninitialized-proto-checkout");
        var missingCheckout = Path.GetFullPath(Path.Combine(root, modulePath.Replace('/', Path.DirectorySeparatorChar)));
        var uninitialized = $" D {modulePath}\0";

        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, uninitialized, [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, uninitialized, []));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, $" D README.md\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, $" M {modulePath}\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, $"D  {modulePath}\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, uninitialized + " M src/app.cs\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root,
            " M SslProto/src/external/other-submodule\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root,
            " m SslProto/src/external/ssl-game-controller\0", [missingCheckout]));
        Assert.Equal(["status", "--porcelain=v1", "--untracked-files=normal", "--ignore-submodules=none", "-z"],
            Launcher.MatchGitStatusArguments);
    }

    /// <summary>未初期化の Proto の準備を断った場合、取得処理を呼ばず、承認段階で中止した記録を残すことを確認します。</summary>
    [Fact]
    public async Task DeclinedUninitializedProtoPlanLeavesTheMissingCheckoutUnprepared()
    {
        const string modulePath = "SslProto/src/external/ssl-game-controller";
        var root = Path.Combine(Path.GetTempPath(), "duck-uninitialized-proto-checkout");
        var missingCheckout = Path.GetFullPath(Path.Combine(root, modulePath.Replace('/', Path.DirectorySeparatorChar)));
        var status = $" D {modulePath}\0";
        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, [missingCheckout]));

        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var plan = new Launcher.MatchPreparationPlan([MissingProto with { WorkingCopyPath = missingCheckout }], engine)
        {
            LocalWorkingCopies = [missingCheckout],
        };
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        var protoPreparations = 0;
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            _ => Task.FromResult(plan),
            _ => { protoPreparations++; return Task.CompletedTask; },
            (_, _, _) => throw new Exception("Docker acquisition must not run"),
            () => false, () => "NO", _ => { }, diagnostics.Add));

        Assert.Contains("declined", error.Message);
        Assert.Equal(0, protoPreparations);
        Assert.Contains(diagnostics, item => item.Stage == FixedMatchDocker.AcquisitionStage.Approval &&
            item.Outcome == FixedMatchDocker.AcquisitionOutcome.Failed &&
            item.ReasonCode == FixedMatchDocker.AcquisitionReasonCode.ApprovalDeclined);
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, []));
    }

    /// <summary>承認の拒否、入力不能、再点検失敗を区別し、試行全体と不足イメージに理由を記録して取得を開始しないことを確認します。</summary>
    [Theory]
    [InlineData(false, "declined", "ApprovalDeclined")]
    [InlineData(false, "eof", "ApprovalUnavailable")]
    [InlineData(false, "io-failure", "ApprovalUnavailable")]
    [InlineData(false, "recheck-failure", "InspectionRecheckFailed")]
    [InlineData(true, "declined", "ApprovalDeclined")]
    [InlineData(true, "eof", "ApprovalUnavailable")]
    [InlineData(true, "io-failure", "ApprovalUnavailable")]
    [InlineData(true, "recheck-failure", "InspectionRecheckFailed")]
    public async Task ApprovalFailuresRecordConsistentAttemptAndPerImageOutcomes(
        bool imageMissing, string scenario, string expectedReason)
    {
        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var image = FixedMatchDocker.FixedImages[0] with { Service = "synthetic-image" };
        var initialPlan = new Launcher.MatchPreparationPlan(imageMissing ? [] : [MissingProto],
            engine with { Missing = imageMissing ? [image] : [] });
        var inspections = 0;
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            stage =>
            {
                if (stage == FixedMatchDocker.AcquisitionStage.InspectionRecheck && scenario == "recheck-failure" && inspections > 0)
                    throw new InvalidOperationException("synthetic inspection failure");
                inspections++;
                return Task.FromResult(initialPlan);
            },
            _ => throw new Exception("No Proto preparation is expected"),
            (_, _, _) => throw new Exception("No Docker acquisition is expected"),
            () => false,
            () => scenario switch
            {
                "declined" => "NO",
                "eof" => null,
                "io-failure" => throw new IOException("synthetic terminal read failure"),
                _ => "OK",
            },
            _ => { }, diagnostics.Add));

        Assert.DoesNotContain("synthetic terminal read failure", error.Message, StringComparison.Ordinal);
        Assert.Equal(imageMissing ? 0 : 1, initialPlan.Proto.Length);
        Assert.Equal(imageMissing ? 1 : 0, initialPlan.Docker.Missing.Length);
        Assert.Contains(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.Failed &&
            item.ReasonCode == Enum.Parse<FixedMatchDocker.AcquisitionReasonCode>(expectedReason));
        var expectedStage = scenario == "recheck-failure"
            ? FixedMatchDocker.AcquisitionStage.InspectionRecheck
            : FixedMatchDocker.AcquisitionStage.Approval;
        if (imageMissing)
            Assert.Contains(diagnostics, item => item.Stage == expectedStage &&
                item.Service == "synthetic-image" &&
                item.Outcome == FixedMatchDocker.AcquisitionOutcome.RejectedBeforeAcquisition &&
                item.ReasonCode == Enum.Parse<FixedMatchDocker.AcquisitionReasonCode>(expectedReason));
        else
            Assert.DoesNotContain(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.RejectedBeforeAcquisition);
        Assert.DoesNotContain(diagnostics, item => item.Outcome is FixedMatchDocker.AcquisitionOutcome.AcquisitionStarted or
            FixedMatchDocker.AcquisitionOutcome.NewlyAcquired);
    }

    /// <summary>未初期化の Proto の準備を承認すると一度だけ準備し、未取得の例外扱いなしで作業ツリーの最終点検が通ることを確認します。</summary>
    [Fact]
    public async Task ApprovedUninitializedProtoPlanCanPrepareAndRestoreCleanCheckout()
    {
        const string modulePath = "SslProto/src/external/ssl-game-controller";
        var root = Path.Combine(Path.GetTempPath(), "duck-uninitialized-proto-checkout");
        var missingCheckout = Path.GetFullPath(Path.Combine(root, modulePath.Replace('/', Path.DirectorySeparatorChar)));
        var status = $" D {modulePath}\0";
        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, [missingCheckout]));

        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var missingPlan = new Launcher.MatchPreparationPlan([MissingProto with { WorkingCopyPath = missingCheckout }], engine)
        {
            LocalWorkingCopies = [missingCheckout],
        };
        var completePlan = new Launcher.MatchPreparationPlan([], engine);
        var prepared = false;
        var protoPreparations = 0;
        var inspections = 0;
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        var result = await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            _ => Task.FromResult(prepared ? completePlan : inspections++ switch
            {
                0 or 1 => missingPlan,
                _ => completePlan,
            }),
            _ =>
            {
                Assert.Equal(1, ++protoPreparations);
                prepared = true;
                status = string.Empty;
                return Task.CompletedTask;
            },
            (_, _, _) => throw new Exception("No Docker acquisition is required"),
            () => false, () => "OK", _ => { }, diagnostics.Add);

        Assert.Equal("engine", result);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(2, inspections);
        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, []));
        Assert.Contains(diagnostics, item => item.Stage == FixedMatchDocker.AcquisitionStage.FinalInspection &&
            item.Outcome == FixedMatchDocker.AcquisitionOutcome.Completed);
    }

    /// <summary>標準試合のイメージ一覧に試合用サービスとビルド用を合わせた10件が揃い、転送用の transfer-base は含まれないことを確認します。</summary>
    [Fact]
    public void StandardMatchPreparationUsesTheCompletePinnedServiceImagePlan()
    {
        Assert.Equal(
            ["simulator", "cm4-sim", "game-controller", "crane", "tigers-blue", "autoref-tigers", "ssl-log-recorder", "match-build-aspnet", "match-build-runtime", "match-build-cm4-helper"],
            FixedMatchDocker.StandardMatchImages.Select(image => image.Service));
        var helperBuilder = FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "match-build-cm4-helper");
        Assert.Equal(FixedCm4TransportHelper.Image, helperBuilder.Reference);
        Assert.Equal("sha256:ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac", helperBuilder.PlatformDigest);
        Assert.Equal("tigersmannheim/sumatra:latest",
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "tigers-blue").Reference);
        Assert.Equal("tigersmannheim/auto-referee:latest",
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "autoref-tigers").Reference);
        Assert.Equal(FixedAutoRefGameLogAgent.Image,
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "autoref-tigers").PlatformReference);
        Assert.Equal("robocupssl/ssl-log-recorder:latest",
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "ssl-log-recorder").Reference);
        Assert.DoesNotContain(FixedMatchDocker.StandardMatchImages, image => image.Service == "transfer-base");
    }

    private static readonly Launcher.ProtoPreparationTarget MissingProto = new("gc", "fixed-commit",
        "https://github.com/RoboCup-SSL/ssl-game-controller", "store/gc", "worktree/gc");

    private static readonly string[] Cm4SourceNames =
    [
        "control_main_posix.c", "transport_control_frontend.c", "transport_control_frontend.h",
        "transport_core.c", "transport_core.h", "transport_path_policy.c", "transport_path_policy.h",
        "transport_server_posix.c", "transport_server_posix.h",
    ];

    private static async Task CreateCm4SourceTreeAsync(string root)
    {
        var sourceDirectory = Path.Combine(root, "native", "cm4-transport");
        Directory.CreateDirectory(sourceDirectory);
        foreach (var name in Cm4SourceNames)
            await File.WriteAllTextAsync(Path.Combine(sourceDirectory, name), $"source:{name}\n");
        var script = Path.Combine(root, "scripts", "prepare-cm4-transport.sh");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        await File.WriteAllTextAsync(script, "#!/usr/bin/env bash\n");
    }

    private static byte[] CreateStaticX64Elf(byte marker)
    {
        var bytes = new byte[128];
        bytes[0] = 0x7f; bytes[1] = (byte)'E'; bytes[2] = (byte)'L'; bytes[3] = (byte)'F';
        bytes[4] = 2; bytes[5] = 1; bytes[6] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), 62);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), 64);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(54), 56);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(56), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), 1);
        bytes[127] = marker;
        return bytes;
    }

    private static async Task WriteBuiltCm4HelperAsync(string[] args, string root, byte marker)
    {
        Assert.Contains("--pull=never", args);
        Assert.Contains("--platform=linux/amd64", args);
        Assert.Contains("--network=none", args);
        Assert.Contains("--read-only", args);
        Assert.Contains(FixedCm4TransportHelper.Image, args);
        var mounts = args.Where(argument => argument.StartsWith("type=bind,source=", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, mounts.Length);
        Assert.Contains(mounts, mount => mount.Contains("/src/scripts/prepare-cm4-transport.sh,readonly", StringComparison.Ordinal));
        Assert.Contains(mounts, mount => mount.Contains("/src/native/cm4-transport,readonly", StringComparison.Ordinal));
        var outputMount = mounts.Single(mount => mount.EndsWith(",target=/out", StringComparison.Ordinal));
        var outputDirectory = outputMount["type=bind,source=".Length..^",target=/out".Length];
        var helper = CreateStaticX64Elf(marker);
        await File.WriteAllBytesAsync(Path.Combine(outputDirectory, "cm4-transport-control"), helper);
        var sourceDirectory = Path.Combine(root, "native", "cm4-transport");
        var lines = new List<string>();
        foreach (var name in Cm4SourceNames)
        {
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(sourceDirectory, name))));
            lines.Add(hash + "  " + name);
        }
        lines.Add(Convert.ToHexString(SHA256.HashData(helper)) + "  cm4-transport-control");
        await File.WriteAllLinesAsync(Path.Combine(outputDirectory, "cm4-transport-control.sha256"), lines);
    }

    /// <summary>承認を断ったときや入力が途切れたとき、または標準入力がリダイレクトされているときは、準備の書き込みも AppHost の起動もしないことを確認します。</summary>
    [Theory]
    [InlineData(false, "NO", "declined", 1, false)]
    [InlineData(false, null, "ended", 1, false)]
    [InlineData(true, "OK", "interactive terminal", 0, false)]
    [InlineData(false, "NO", "declined", 1, true)]
    [InlineData(false, null, "ended", 1, true)]
    [InlineData(true, "OK", "interactive terminal", 0, true)]
    public async Task RefusalEofAndRedirectedInputStopBeforeWriting(bool redirected, string? answer, string reason,
        int expectedReads, bool standardMatch)
    {
        var runner = new FixedImageRunner(false, false, false, standardMatchImages: standardMatch);
        var output = new List<string>();
        var reads = 0;

        var appHostStarts = 0;
        async Task StartAfterPreparationAsync()
        {
            await Launcher.PrepareMatchInputsAsync(
            async () => new([MissingProto], await FixedMatchDocker.InspectAsync(runner.Run,
                images: standardMatch ? FixedMatchDocker.StandardMatchImages : FixedMatchDocker.FixedImages,
                requirePlatformReferences: standardMatch)),
            _ => throw new Exception("Proto placement must not run"),
            _ => throw new Exception("Docker acquisition must not run"),
            () => redirected, () => { reads++; return answer; }, output.Add, standardMatch);
            appHostStarts++;
        }
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(StartAfterPreparationAsync);

        Assert.Contains(reason, failure.Message);
        Assert.Contains(standardMatch
            ? "dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match"
            : "--windows-match-diagnostic --prepare-missing", failure.Message);
        if (standardMatch) Assert.Contains("--play-docker-match", failure.Message);
        Assert.Equal(expectedReads, reads);
        Assert.Equal(0, appHostStarts);
        Assert.Contains(output, line => line.Contains(MissingProto.Url) && line.Contains(MissingProto.Commit) &&
            line.Contains(MissingProto.ObjectStorePath) && line.Contains(MissingProto.WorkingCopyPath));
        var firstImage = (standardMatch ? FixedMatchDocker.StandardMatchImages : FixedMatchDocker.FixedImages)[0];
        var firstReference = FixedMatchDocker.SelectReference(firstImage, standardMatch);
        Assert.Contains(output, line => line.Contains(firstReference) &&
            line.Contains("linux/amd64") && line.Contains("desktop-linux (engine-id)"));
        Assert.Empty(runner.Pulls);
    }

    /// <summary>一度承認した計画でも、再点検で Proto の保存先や Docker の取得対象などが変われば、書き込まずに中止することを確認します。</summary>
    [Theory]
    [InlineData("proto-store", false)]
    [InlineData("local-checkout", false)]
    [InlineData("docker-reference", false)]
    [InlineData("docker-engine", false)]
    [InlineData("all-complete", false)]
    [InlineData("proto-store", true)]
    [InlineData("local-checkout", true)]
    [InlineData("docker-reference", true)]
    [InlineData("docker-engine", true)]
    [InlineData("all-complete", true)]
    public async Task ChangedPlanStopsAfterOneApprovalBeforeAnyPreparation(string changedPart, bool standardMatch)
    {
        var runner = new FixedImageRunner(false, false, false, standardMatchImages: standardMatch);
        var images = standardMatch ? FixedMatchDocker.StandardMatchImages : FixedMatchDocker.FixedImages;
        var initial = new Launcher.MatchPreparationPlan([MissingProto], await FixedMatchDocker.InspectAsync(runner.Run,
            images: images, requirePlatformReferences: standardMatch))
        {
            LocalWorkingCopies = changedPart == "local-checkout" ? ["worktree/gc"] : [],
        };
        var nextProto = changedPart == "proto-store" ? MissingProto with { ObjectStorePath = "store/changed" } : MissingProto;
        var nextImage = images[1];
        var revised = new Launcher.MatchPreparationPlan([nextProto], initial.Docker with
        {
            Missing = changedPart == "docker-reference" ? [nextImage] : [],
            Engine = changedPart == "docker-engine" ? "other-engine|linux|amd64|version|Docker Desktop" : initial.Docker.Engine,
            References = changedPart == "docker-reference"
                ? initial.Docker.References.Where(item => item.Reference != nextImage.Reference && item.Reference != nextImage.PinnedReference).ToArray()
                : initial.Docker.References
        })
        {
            LocalWorkingCopies = changedPart == "local-checkout" ? ["worktree/changed"] : [],
        };
        if (changedPart == "all-complete")
            revised = new([], revised.Docker with { Missing = [] });
        var inspections = 0;
        var prompts = 0;
        var writes = new List<string>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(() => Task.FromResult(inspections++ switch
        {
            0 => initial,
            _ => revised
        }),
            approved => { writes.Add(Assert.Single(approved.Proto).ObjectStorePath); return Task.CompletedTask; },
            docker => { writes.Add(Assert.Single(docker.Missing).Service); return Task.CompletedTask; },
            () => false, () =>
            {
                Assert.Empty(writes);
                prompts++;
                return "OK";
            }, _ => { }, standardMatch: standardMatch));

        Assert.Contains("plan changed after confirmation", error.Message);
        Assert.Equal(1, prompts);
        Assert.Equal(2, inspections);
        Assert.Empty(writes);
        Assert.Empty(runner.Pulls);
    }

    /// <summary>Proto、ローカルの作業ツリー、Docker イメージの準備についてまとめて一度だけ承認を求め、Proto の準備とイメージの取得を各1回行うことを確認します。</summary>
    [Fact]
    public async Task OneApprovedCombinedPlanUsesOneProtoAndOneDockerPreparationOwner()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true);
        var dockerPlan = await FixedMatchDocker.InspectAsync(runner.Run);
        var initial = new Launcher.MatchPreparationPlan([MissingProto], dockerPlan)
        {
            LocalWorkingCopies = ["worktree/gc"],
        };
        var inspections = 0;
        var prompts = 0;
        var protoPreparations = 0;
        var dockerAcquisitions = 0;
        var shown = new List<string>();

        await Launcher.PrepareMatchInputsAsync(async () => inspections++ switch
        {
            0 or 1 => initial,
            _ => new([], await FixedMatchDocker.InspectAsync(runner.Run))
        },
            approved =>
            {
                Assert.Equal(MissingProto, Assert.Single(approved.Proto));
                Assert.Equal(new[] { "worktree/gc" }, approved.LocalWorkingCopies);
                protoPreparations++;
                return Task.CompletedTask;
            },
            approved =>
            {
                Assert.Equal(dockerPlan.Missing, approved.Missing);
                dockerAcquisitions++;
                return FixedMatchDocker.AcquireAsync(runner.Run, approved);
            },
            () => false,
            () => { prompts++; return "OK"; },
            shown.Add);

        Assert.Equal(4, inspections);
        Assert.Equal(1, prompts);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(1, dockerAcquisitions);
        Assert.Contains(shown, line => line.Contains("worktree/gc"));
        Assert.Contains(shown, line => line.Contains(FixedMatchDocker.FixedImages[0].PinnedReference));
        Assert.Contains(shown, line => line.Contains(FixedMatchDocker.FixedImages[1].PinnedReference));
        Assert.Equal(dockerPlan.Missing.Select(image => image.PinnedReference), runner.Pulls);
    }

    /// <summary>標準試合では Proto の固定コミット、作業先、実際に取得するイメージを一括表示し、一度の承認後に再点検して準備することを確認します。</summary>
    [Fact]
    public async Task StandardMatchShowsOneCombinedPlanAndRechecksItAfterApproval()
    {
        var image = FixedMatchDocker.StandardMatchImages.Single(item => item.Service == "autoref-tigers");
        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "registry", [image], [])
        { RequiresPlatformReferences = true };
        var acquiredEngine = engine with
        {
            Missing = [],
            References = [new(image.PlatformReference, "default-id", "platform-id", image.PlatformDigest)]
        };
        var inspections = 0;
        var prompts = 0;
        var protoPreparations = 0;
        var dockerAcquisitions = 0;
        var prepared = false;
        var shown = new List<string>();
        var result = await Launcher.PrepareMatchInputsAsync(
            () =>
            {
                inspections++;
                var docker = dockerAcquisitions == 0 ? engine : acquiredEngine;
                return Task.FromResult(new Launcher.MatchPreparationPlan(prepared ? [] : [MissingProto], docker)
                { LocalWorkingCopies = prepared ? [] : ["worktree/gc"] });
            },
            plan => { protoPreparations++; Assert.Equal("fixed-commit", Assert.Single(plan.Proto).Commit); prepared = true; return Task.CompletedTask; },
            plan => { dockerAcquisitions++; Assert.Equal(image, Assert.Single(plan.Missing)); return Task.CompletedTask; },
            () => false,
            () => { prompts++; return "OK"; },
            shown.Add,
            standardMatch: true);

        Assert.Equal("engine", result);
        Assert.Equal(4, inspections);
        Assert.Equal(1, prompts);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(1, dockerAcquisitions);
        Assert.Contains(shown, line => line.Contains(MissingProto.Url) && line.Contains(MissingProto.Commit));
        Assert.Contains(shown, line => line.Contains("local checkout") && line.Contains("worktree/gc"));
        Assert.Contains(shown, line => line.Contains(FixedMatchDocker.SelectReference(image, requirePlatformReferences: true)) &&
            line.Contains(image.PlatformDigest) && line.Contains("linux/amd64"));
    }

    /// <summary>Proto の準備後に承認時の計画と食い違いが生じたら、Docker イメージの取得前に中止することを確認します。</summary>
    [Fact]
    public async Task ProtoPlanDriftAfterPreparationStopsBeforeDockerAcquisition()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true);
        var dockerPlan = await FixedMatchDocker.InspectAsync(runner.Run);
        var approved = new Launcher.MatchPreparationPlan([MissingProto], dockerPlan)
        {
            LocalWorkingCopies = ["worktree/gc"],
        };
        var drifted = new Launcher.MatchPreparationPlan([], dockerPlan)
        {
            LocalWorkingCopies = ["worktree/gc"],
        };
        var inspections = 0;
        var protoPreparations = 0;
        var dockerAcquisitions = 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            () => Task.FromResult(inspections++ < 2 ? approved : drifted),
            plan =>
            {
                Assert.Equal(approved.Proto, plan.Proto);
                protoPreparations++;
                return Task.CompletedTask;
            },
            async plan =>
            {
                dockerAcquisitions++;
                await FixedMatchDocker.AcquireAsync(runner.Run, plan);
            },
            () => false,
            () => "OK",
            _ => { }));

        Assert.Equal(3, inspections);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(0, dockerAcquisitions);
        Assert.Empty(runner.Pulls);
        Assert.Contains("inputs changed before Docker acquisition", error.Message);
    }

    /// <summary>承認を待つ間に不足がすべて解消した場合も計画の変更とみなし、処理を続けず再実行を求めることを確認します。</summary>
    [Fact]
    public async Task PlanBecomingCompleteDuringApprovalRequiresRerun()
    {
        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            () => Task.FromResult(new Launcher.MatchPreparationPlan(calls++ == 0 ? [MissingProto] : [], engine)),
            _ => throw new Exception("unexpected placement"), _ => throw new Exception("unexpected pull"),
            () => false, () => "OK", _ => { }));
        Assert.Contains("plan changed after confirmation", error.Message);
        Assert.Contains("Rerun", error.Message);
        Assert.Equal(2, calls);
    }

    /// <summary>Proto とイメージの準備を終えた後の最終点検で、入力不足や Docker エンジンの変更、点検失敗を検出すると中止することを確認します。</summary>
    [Theory]
    [InlineData("proto-missing")]
    [InlineData("docker-missing")]
    [InlineData("engine-changed")]
    [InlineData("inspection-failed")]
    public async Task CombinedReadOnlyRecheckStopsAfterBothPreparations(string failure)
    {
        var runner = new FixedImageRunner(false, false, false);
        var docker = await FixedMatchDocker.InspectAsync(runner.Run);
        var calls = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            () =>
            {
                calls.Add("inspect");
                if (!calls.Contains("proto"))
                    return Task.FromResult(new Launcher.MatchPreparationPlan([MissingProto], docker));
                if (!calls.Contains("pull"))
                    return Task.FromResult(new Launcher.MatchPreparationPlan([], docker));
                if (failure == "inspection-failed")
                    throw new InvalidOperationException("synthetic read failure");
                return Task.FromResult(new Launcher.MatchPreparationPlan(
                    failure == "proto-missing" ? [MissingProto] : [],
                    docker with
                    {
                        Missing = failure == "docker-missing" ? docker.Missing : [],
                        Engine = failure == "engine-changed" ? "other-engine" : docker.Engine
                    }));
            },
            _ => { calls.Add("proto"); return Task.CompletedTask; },
            _ => { calls.Add("pull"); return Task.CompletedTask; },
            () => false, () => "OK", _ => { }));
        Assert.Contains(failure == "inspection-failed" ? "synthetic read failure" : "after preparation", error.Message);
        Assert.Equal(new[] { "inspect", "inspect", "proto", "inspect", "pull", "inspect" }, calls);
    }

    /// <summary>最初のイメージを取得した後で Proto の前提が崩れた場合、次のイメージを取得せずに失敗を返すことを確認します。</summary>
    [Fact]
    public async Task ProtoDriftBetweenImagePullsStopsTheNextPull()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true);
        var approved = await FixedMatchDocker.InspectAsync(runner.Run);
        var prePullChecks = 0;

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => FixedMatchDocker.AcquireAsync(
            runner.Run,
            approved,
            () =>
            {
                if (++prePullChecks == 2)
                    throw new InvalidOperationException("Proto inputs changed before the next Docker image pull.");
                return Task.CompletedTask;
            }));

        Assert.Contains("ReasonCode=PreAcquisitionCheckFailed", error.Message);
        Assert.Equal(2, prePullChecks);
        Assert.Equal(approved.Missing[0].PinnedReference, Assert.Single(runner.Pulls));
    }

    /// <summary>取得のたびに残りの計画を照合し、参照やキャッシュが変わった場合や点検に失敗した場合は2件目を取得しないことを確認します。</summary>
    [Theory]
    [InlineData("stable", 2)]
    [InlineData("tag-appeared", 1)]
    [InlineData("reference-appeared", 1)]
    [InlineData("cached-disappeared", 1)]
    [InlineData("inspection-failed", 1)]
    public async Task EveryPullRequiresTheRemainingApprovedDockerPlanAndReferences(string change, int pulls)
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true, changeAfterFirstPull: change);
        var approved = await FixedMatchDocker.InspectAsync(runner.Run);
        Assert.Equal(2, approved.Missing.Length);
        if (change == "stable")
            await FixedMatchDocker.AcquireAsync(runner.Run, approved);
        else
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => FixedMatchDocker.AcquireAsync(runner.Run, approved));
        Assert.Equal(approved.Missing.Take(pulls).Select(image => image.PinnedReference), runner.Pulls);
    }

    /// <summary>不足していたシミュレーターの取得中に CM4 のタグが消えた場合、取得自体が成功しても最終点検で拒むことを確認します。</summary>
    [Fact]
    public async Task FinalInspectionRejectsCm4TagDisappearingDuringTheOnlyPull()
    {
        var runner = new FixedImageRunner(false, false, false, changeAfterFirstPull: "cm4-tag-disappeared");
        var before = await FixedMatchDocker.InspectAsync(runner.Run);
        Assert.Equal("simulator", Assert.Single(before.Missing).Service);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
            _ => throw new Exception("unexpected Proto placement"),
            plan => FixedMatchDocker.AcquireAsync(runner.Run, plan),
            () => false, () => "OK", _ => { }));

        Assert.Contains("after preparation", error.Message);
        Assert.Equal(before.Missing[0].PinnedReference, Assert.Single(runner.Pulls));
        Assert.Empty((await FixedMatchDocker.InspectAsync(runner.Run)).Missing);
    }

    /// <summary>設定ディレクトリが未作成なら既定値を使い、パスの不正や読み取り不能の場合は対象パスを示して承認前に中止することを確認します。</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("missing-parent")]
    [InlineData("output-file")]
    [InlineData("parent-file")]
    [InlineData("apphost-file")]
    [InlineData("denied")]
    [InlineData("io-error")]
    [InlineData("listing-disappeared")]
    [InlineData("invalid-path")]
    public async Task SettingsInspectionStopsBeforeApprovalForUnusablePaths(string failure)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-image-path-");
        try
        {
            var root = failure == "invalid-path" ? string.Empty : temporary.FullName;
            var appHost = Path.Combine(root, "Testing", "Duck.Testing.AppHost");
            var debug = Path.Combine(appHost, "bin", "Debug");
            var output = Path.Combine(debug, "net10.0");
            var blockedPath = failure switch
            {
                "output-file" => output,
                "parent-file" => debug,
                "apphost-file" => appHost,
                "invalid-path" => root,
                _ => output
            };
            if (failure.EndsWith("-file", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(blockedPath)!);
                File.WriteAllText(blockedPath, "fixture obstruction");
            }
            else if (failure == "missing")
                Directory.CreateDirectory(debug);
            else if (failure is not ("missing-parent" or "invalid-path"))
                Directory.CreateDirectory(output);

            IEnumerable<string> Enumerate(string directory, string pattern, EnumerationOptions options)
            {
                Assert.Equal("appsettings*.json", pattern);
                Assert.False(options.IgnoreInaccessible);
                if (directory != output)
                    return [];
                return failure switch
                {
                    "denied" => throw new UnauthorizedAccessException("synthetic denied listing"),
                    "io-error" => throw new IOException("synthetic listing failure"),
                    "listing-disappeared" => throw new DirectoryNotFoundException("synthetic disappearance after path inspection"),
                    _ => throw new Exception("A missing or obstructed directory must not be enumerated.")
                };
            }

            if (failure is "missing" or "missing-parent")
            {
                Assert.Equal(FixedMatchDocker.SimulatorTag, FixedMatchDocker.ResolveLauncherImageSettings(root, [], Enumerate).Simulator);
                return;
            }

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Launcher.PrepareMatchInputsAsync(
                () =>
                {
                    FixedMatchDocker.ResolveLauncherImageSettings(root, [], Enumerate);
                    throw new Exception("Must stop before inspecting Docker inputs.");
                },
                _ => throw new Exception("Must stop before Proto placement."),
                _ => throw new Exception("Must stop before Docker acquisition."),
                () => throw new Exception("Must stop before approval."), () => throw new Exception("Must stop before approval."),
                _ => throw new Exception("Must stop before presenting a plan.")));
            Assert.Contains("Cannot inspect AppHost settings", error.Message);
            Assert.Contains($"'{blockedPath}'", error.Message);
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>許可されていないタグの変更を拒み、上書きを許可した場合も検証したイメージ設定をそのまま AppHost に渡すことを確認します。</summary>
    [Fact]
    public void LauncherValidatesEffectiveTagsAndPassesTheSameSettingsToAppHost()
    {
        var directory = Directory.CreateTempSubdirectory("duck-image-settings-");
        try
        {
            var settings = FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("testing__crane__imagetag", FixedMatchDocker.CraneTag)]);
            var arguments = settings.CreateAppHostArguments().Select(argument => argument[2..].Split('=', 2))
                .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
            Assert.Equal(settings, FixedMatchDocker.ResolveStandardImageSettings(arguments.GetValueOrDefault));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "other")]));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Cm4Sim__ImageTag", FixedMatchDocker.Cm4Tag), new("Testing:Cm4Sim:ImageTag", "other")]));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("DOTNET_Testing__Crane__ImageTag", "other")]));
            var configuredTags = FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "current"), new("Testing__Cm4Sim__ImageTag", "cm4-current"),
                    new("Testing__Crane__ImageTag", "scenario-current"), new("Testing__GameController__ImageTag", "gc-current")],
                allowTagOverrides: true);
            Assert.Equal("current", configuredTags.Simulator);
            Assert.Equal("cm4-current", configuredTags.Cm4);
            Assert.Equal("scenario-current", configuredTags.Crane);
            Assert.Equal("gc-current", configuredTags.GameController);
            Assert.Equal(configuredTags, FixedMatchDocker.ResolveStandardImageSettings(
                configuredTags.CreateAppHostArguments().Select(argument => argument[2..].Split('=', 2))
                    .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase).GetValueOrDefault,
                allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__GameController__ImageTag", "elsewhere/ssl-game-controller:latest")], allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "ghcr.io/other/image:current")], allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "repo@sha256:abc")], allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("DOTNET_CONTENTROOT", "elsewhere")]));
            File.WriteAllText(Path.Combine(directory.FullName, "appsettings.Development.json"), "{}");
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName, []));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>--play-docker-match だけで試合用イメージのタグが決まり、AppHost に試合モードと RVO2 を渡すことを確認します。</summary>
    [Fact]
    public void PlayMatchLocksMatchTagsAndAppHostModeWithoutAnExtraFlag()
    {
        var directory = Directory.CreateTempSubdirectory("duck-standard-match-image-settings-");
        try
        {
            var options = Launcher.Options.Parse(["--play-docker-match"]);
            var settings = FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName, [], standardMatch: options.DockerMatch);
            var arguments = settings.CreateAppHostArguments(options.DockerMatch);

            Assert.True(options.DockerMatch);
            Assert.False(options.PrepareMissing);
            Assert.Contains("tigers-blue", FixedMatchDocker.StandardMatchImages.Select(image => image.Service));
            Assert.Contains("autoref-tigers", FixedMatchDocker.StandardMatchImages.Select(image => image.Service));
            Assert.Equal("latest", settings.Simulator);
            Assert.Equal(FixedMatchDocker.Cm4Tag, settings.Cm4);
            Assert.Equal("scenario-develop", settings.Crane);
            Assert.Contains("--Testing:Mode=match", arguments);
            Assert.Contains("--Testing:Crane:Planner=rvo2", arguments);
            Assert.Equal(settings, FixedMatchDocker.ResolveStandardImageSettings(
                key => key switch
                {
                    "Testing:Simulator:ImageTag" => "latest",
                    "Testing:Cm4Sim:ImageTag" => FixedMatchDocker.Cm4Tag,
                    "Testing:Crane:ImageTag" => "scenario-develop",
                    _ => null
                }, standardMatch: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(
                directory.FullName, [new("Testing__Simulator__ImageTag", FixedMatchDocker.SimulatorTag)], standardMatch: true));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>必要な入力が揃っていれば確認や追加取得を省き、全サービスのイメージを再利用した記録を残すことを確認します。</summary>
    [Fact]
    public async Task CompleteInputsSkipConfirmationAndAcquisition()
    {
        var runner = new FixedImageRunner(false, false, false, allPresent: true, standardMatchImages: true);
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
                requirePlatformReferences: true)),
            _ => throw new Exception("Proto placement must not run"),
            (_, _, _) => throw new Exception("Docker acquisition must not run"),
            () => throw new Exception("Terminal check must not run"),
            () => throw new Exception("Prompt must not run"), _ => throw new Exception("No plan to show"),
            diagnostics.Add, standardMatch: true);
        Assert.Empty(runner.Pulls);
        var reused = diagnostics.Where(item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.CacheReused).ToArray();
        Assert.Equal(FixedMatchDocker.StandardMatchImages.Count, reused.Length);
        Assert.Contains(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.Started);
        Assert.Contains(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.Completed);
        Assert.All(diagnostics, item =>
        {
            Assert.NotEqual(Guid.Empty, item.AttemptId);
        });
        Assert.Equal(FixedMatchDocker.StandardMatchImages.Select(image => image.Service).Order(),
            reused.Select(item => item.Service).Order());
    }

    /// <summary>固定参照の取得成功、承認拒否、取得失敗を区別し、認証情報を出さずに同じ試行 ID で結果を記録することを確認します。</summary>
    [Theory]
    [InlineData("acquired", "NewlyAcquired", 1)]
    [InlineData("declined", "RejectedBeforeAcquisition", 0)]
    [InlineData("pull-failed", "AcquisitionFailed", 1)]
    public async Task FixedReferencePreparationRecordsOutcomeWithOneSanitizedAttempt(string scenario,
        string expectedOutcome, int expectedPulls)
    {
        var runner = new FixedImageRunner(false, scenario == "pull-failed", false,
            pullOutput: scenario == "acquired"
                ? "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete\nStatus: Downloaded newer image" : "");
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();

        var operation = Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
            _ => Task.CompletedTask,
            (plan, attemptId, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                attemptId: attemptId, recordDiagnostic: record),
            () => false,
            () => scenario == "declined" ? "NO" : "OK",
            _ => { }, diagnostics.Add);

        if (scenario == "acquired")
            await operation;
        else
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => operation);

        var diagnostic = Assert.Single(diagnostics, item => item.Outcome.ToString() == expectedOutcome);
        var image = FixedMatchDocker.FixedImages.Single(item => item.Service == diagnostic.Service);
        Assert.NotEqual(Guid.Empty, diagnostic.AttemptId);
        Assert.All(diagnostics, item => Assert.Equal(diagnostic.AttemptId, item.AttemptId));
        Assert.Equal(FixedMatchDocker.SelectReference(image, requirePlatformReferences: false), diagnostic.Reference);
        Assert.Equal(expectedOutcome, diagnostic.Outcome.ToString());
        Assert.Equal(expectedPulls, runner.Pulls.Count);
        var serializedDiagnostics = System.Text.Json.JsonSerializer.Serialize(diagnostics);
        Assert.DoesNotContain("synthetic failure", serializedDiagnostics, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("authorization", serializedDiagnostics, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>取得に成功しても、標準出力で実際のレイヤー転送と完了を確認できる場合だけ新規取得とし、再利用や判定不能と区別することを確認します。</summary>
    [Theory]
    [InlineData("Status: Image is up to date for fixed/image:tag", "", "CacheReused")]
    [InlineData("0123456789ab: Already exists\nabcdef012345: Already exists\nStatus: Downloaded newer image", "", "CacheReused")]
    [InlineData("0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("Warning: 0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("", "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete", "Unknown")]
    [InlineData("0123456789ab: Downloading 123/123\n0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("", "Status: Image is up to date for fixed/image:tag", "Unknown")]
    [InlineData("0123456789ab: Already exists\n0123456789ab: Pull complete", "", "CacheReused")]
    [InlineData("0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete", "", "NewlyAcquired")]
    [InlineData("0123456789ab: Downloading 0B/1.0MB\n0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("", "", "Unknown")]
    public async Task SuccessfulPullCountsAsNewOnlyWhenOutputShowsLayerAcquisition(string stdout, string stderr,
        string expectedOutcome)
    {
        var runner = new FixedImageRunner(false, false, false, pullOutput: stdout, pullError: stderr);
        var approved = await FixedMatchDocker.InspectAsync(runner.Run);
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();

        await FixedMatchDocker.AcquireAsync(runner.Run, approved, recordDiagnostic: diagnostics.Add);

        Assert.Single(runner.Pulls);
        Assert.Equal(expectedOutcome, Assert.Single(diagnostics,
            item => item.Outcome.ToString() == expectedOutcome).Outcome.ToString());
        var serializedDiagnostics = System.Text.Json.JsonSerializer.Serialize(diagnostics);
        if (!string.IsNullOrEmpty(stdout))
            Assert.DoesNotContain(stdout, serializedDiagnostics, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(stderr))
            Assert.DoesNotContain(stderr, serializedDiagnostics, StringComparison.Ordinal);
    }

    /// <summary>初回の Docker 情報やイメージの点検に失敗しても、エラー出力の機密情報を伏せて試行 ID と失敗理由を保存することを確認します。</summary>
    [Theory]
    [InlineData("info", "DockerCommandFailed")]
    [InlineData("inspect", "DockerImageInspectionFailed")]
    public async Task InitialDockerInspectionFailureIsRedactedAndPersistedWithAttemptContext(string failAt, string reasonCode)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-inspection-failure-");
        try
        {
            var attemptId = Guid.NewGuid();
            var launchId = "launch-fixed-inspection";
            var stackId = "stack-fixed-inspection";
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId, launchId, stackId);
            const string secretStderr = "Authorization: Bearer do-not-log-this";

            async Task<Launcher.MatchPreparationPlan> Inspect()
            {
                Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] arguments)
                {
                    if (failAt == "info" && arguments.Contains("info"))
                        return Task.FromResult((1, "", secretStderr));
                    if (failAt == "inspect" && arguments.Contains("image"))
                        return Task.FromResult((1, "", secretStderr));
                    if (arguments.Contains("info"))
                        return Task.FromResult((0, "engine-id|linux|amd64|29.9.1|Docker Desktop", ""));
                    return Task.FromResult((1, "", secretStderr));
                }

                return new([], await FixedMatchDocker.InspectAsync(Run));
            }

            var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
                Launcher.PrepareMatchInputsWithDiagnosticsAsync(Inspect, _ => Task.CompletedTask,
                    (_, _, _) => throw new Exception("Docker acquisition must not run"),
                    () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId));

            Assert.DoesNotContain(secretStderr, failure.Message, StringComparison.Ordinal);
            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            Assert.DoesNotContain(secretStderr, persisted, StringComparison.Ordinal);
            Assert.Contains($"\"AttemptId\":\"{attemptId}\"", persisted, StringComparison.Ordinal);
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains("\"Stage\":\"InitialInspection\"", StringComparison.Ordinal) &&
                line.Contains($"\"ReasonCode\":\"{reasonCode}\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"Failed\"", StringComparison.Ordinal));
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>準備から起動要求まで同じ試行 ID を使い、取得出力の原文を残さないことを確認します。環境変数で指定した場合のみ、JSON のリフレクションが無効なことも検証します。</summary>
    [Fact]
    public async Task PreparationJournalCorrelatesStartAcquisitionFinishAndStartupWithoutRawPullOutput()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-attempt-journal-");
        try
        {
            var attemptId = Guid.NewGuid();
            var launchId = "launch-検証";
            var stackId = "stack-試験";
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId, launchId, stackId);
            var runner = new FixedImageRunner(false, false, false,
                pullOutput: "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete",
                pullError: "Authorization: Bearer do-not-persist-this-output");

            await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
                async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
                _ => Task.CompletedTask,
                (plan, id, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan, attemptId: id, recordDiagnostic: record),
                () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId);
            journal.Record(FixedMatchDocker.CreateDiagnostic(attemptId, FixedMatchDocker.AcquisitionStage.LauncherStartup,
                FixedMatchDocker.AcquisitionOutcome.StartupRequested, FixedMatchDocker.AcquisitionReasonCode.AppHostStartupRequested));
            journal.Record(FixedMatchDocker.CreateDiagnostic(attemptId, FixedMatchDocker.AcquisitionStage.LauncherStartup,
                FixedMatchDocker.AcquisitionOutcome.StartupCompleted));

            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            if (Environment.GetEnvironmentVariable("DUCK_TEST_REQUIRE_JSON_REFLECTION_DISABLED") == "1")
            {
                const string reflectionSwitch = "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault";
                Assert.True(AppContext.TryGetSwitch(reflectionSwitch, out var reflectionEnabled));
                Assert.False(reflectionEnabled);
                Assert.False(System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault);
            }
            Assert.False(persisted.StartsWith('\uFEFF'));
            Assert.DoesNotContain("do-not-persist-this-output", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("Downloading", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("Pull complete", persisted, StringComparison.Ordinal);
            Assert.Contains($"\"AttemptId\":\"{attemptId}\"", persisted, StringComparison.Ordinal);
            Assert.All(persisted.Split(Environment.NewLine).Where(line => !string.IsNullOrWhiteSpace(line)), line =>
                Assert.Contains($"\"AttemptId\":\"{attemptId}\"", line, StringComparison.Ordinal));
            Assert.Contains("\"Outcome\":\"Started\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"AcquisitionStarted\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"NewlyAcquired\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"Completed\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"StartupRequested\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"StartupCompleted\"", persisted, StringComparison.Ordinal);
            using var firstRecord = System.Text.Json.JsonDocument.Parse(persisted.Split(Environment.NewLine)[0]);
            var first = firstRecord.RootElement;
            Assert.Equal(attemptId, first.GetProperty("AttemptId").GetGuid());
            Assert.Equal("Attempt", first.GetProperty("Stage").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, first.GetProperty("Service").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, first.GetProperty("Reference").ValueKind);
            Assert.Equal("Started", first.GetProperty("Outcome").GetString());
            Assert.Equal("None", first.GetProperty("ReasonCode").GetString());
            Assert.Equal(launchId, first.GetProperty("LaunchId").GetString());
            Assert.Equal(stackId, first.GetProperty("StackId").GetString());
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>Docker 情報の取得が初回点検、取得直前、最終点検のどこで失敗したかを記録し、エラー出力の機密情報を残さないことを確認します。</summary>
    [Theory]
    [InlineData("InitialInspection", 0)]
    [InlineData("PreAcquisitionCheck", 0)]
    [InlineData("FinalInspection", 1)]
    public async Task ProductionPreparationWiringPersistsEachInspectionStageAndRedactsDockerInfoFailure(
        string failedStageName, int expectedPulls)
    {
        var failedStage = Enum.Parse<FixedMatchDocker.AcquisitionStage>(failedStageName);
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-stage-journal-");
        try
        {
            var attemptId = Guid.NewGuid();
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId,
                "launch-stage-failure", "stack-stage-failure");
            var runner = new FixedImageRunner(false, false, false,
                pullOutput: "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete");
            const string secretStderr = "Authorization: Bearer stage-secret";

            async Task<Launcher.MatchPreparationPlan> Inspect(FixedMatchDocker.AcquisitionStage stage)
            {
                async Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] arguments)
                {
                    if (stage == failedStage && arguments.Contains("info") && !arguments.Contains("RegistryConfig"))
                        return (1, "", secretStderr);
                    return await runner.Run(arguments);
                }

                return new([], await FixedMatchDocker.InspectAsync(Run, failureStage: stage));
            }

            var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
                Launcher.PrepareMatchInputsWithDiagnosticsAsync(Inspect, _ => Task.CompletedTask,
                    (plan, id, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                        attemptId: id, recordDiagnostic: record),
                    () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId));

            Assert.DoesNotContain(secretStderr, failure.Message, StringComparison.Ordinal);
            Assert.Equal(expectedPulls, runner.Pulls.Count);
            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            Assert.DoesNotContain(secretStderr, persisted, StringComparison.Ordinal);
            Assert.All(persisted.Split(Environment.NewLine).Where(line => !string.IsNullOrWhiteSpace(line)), line =>
                Assert.Contains($"\"AttemptId\":\"{attemptId}\"", line, StringComparison.Ordinal));
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains($"\"Stage\":\"{failedStage}\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"InspectionFailed\"", StringComparison.Ordinal) &&
                line.Contains("\"ReasonCode\":\"DockerCommandFailed\"", StringComparison.Ordinal));
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains($"\"Stage\":\"{failedStage}\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"Failed\"", StringComparison.Ordinal) &&
                line.Contains("\"ReasonCode\":\"DockerCommandFailed\"", StringComparison.Ordinal));
            if (failedStage == FixedMatchDocker.AcquisitionStage.FinalInspection)
            {
                Assert.Contains("\"Stage\":\"InitialInspection\",\"Service\":null,\"Reference\":null,\"Outcome\":\"InspectionCompleted\"", persisted, StringComparison.Ordinal);
                Assert.Contains("\"Stage\":\"PreAcquisitionCheck\",\"Service\":null,\"Reference\":null,\"Outcome\":\"InspectionCompleted\"", persisted, StringComparison.Ordinal);
                Assert.Contains("\"Outcome\":\"NewlyAcquired\"", persisted, StringComparison.Ordinal);
            }
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>イメージ取得後の検証に失敗した場合は元の試行 ID で失敗理由と終了を記録し、未加工のエラーを残さないことを確認します。</summary>
    [Fact]
    public async Task PostPullInspectionFailureWritesTerminalEventWithTheOriginalAttemptId()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-post-pull-failure-");
        try
        {
            var attemptId = Guid.NewGuid();
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId, "launch-post-pull", "stack-post-pull");
            var runner = new FixedImageRunner(false, false, false,
                pullOutput: "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete",
                failPostPullInspection: true);

            var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
                Launcher.PrepareMatchInputsWithDiagnosticsAsync(
                    async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
                    _ => Task.CompletedTask,
                    (plan, id, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan, attemptId: id, recordDiagnostic: record),
                    () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId));

            Assert.DoesNotContain("do-not-log-this", failure.Message, StringComparison.Ordinal);
            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            Assert.Contains($"\"AttemptId\":\"{attemptId}\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Stage\":\"PostPullVerification\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"ReasonCode\":\"PostPullImageVerificationFailed\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"AcquisitionFailed\"", persisted, StringComparison.Ordinal);
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains("\"Stage\":\"PostPullVerification\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"Failed\"", StringComparison.Ordinal) &&
                line.Contains("\"ReasonCode\":\"PostPullImageVerificationFailed\"", StringComparison.Ordinal));
            Assert.DoesNotContain("do-not-log-this", persisted, StringComparison.Ordinal);
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>不足する cm4-sim の取得と取得後の点検で、同じプラットフォーム用ダイジェストを参照することを確認します。</summary>
    [Fact]
    public async Task EmptyMatchStoreAcquiresAndStartsCm4ByTheSamePlatformDigestReference()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true,
            standardMatchImages: true, missingSimulator: false);
        var cm4 = FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "cm4-sim");
        var before = await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
            requirePlatformReferences: true);
        Assert.Equal(cm4, Assert.Single(before.Missing));

        await FixedMatchDocker.AcquireAsync(runner.Run, before, images: FixedMatchDocker.StandardMatchImages,
            requirePlatformReferences: true);

        Assert.Equal(cm4.PlatformReference, Assert.Single(runner.Pulls));
        var after = await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
            requirePlatformReferences: true);
        Assert.Empty(after.Missing);
        Assert.Equal(cm4.PlatformReference, Assert.Single(after.Present, image => image.Service == "cm4-sim").Reference);
    }

    /// <summary>標準試合の承認時の出力に示す cm4-sim の参照が、実際に取得コマンドへ渡す参照と一致することを確認します。</summary>
    [Fact]
    public async Task StandardMatchApprovalDisplaysTheExactPlatformReferenceThatWillBePulled()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true,
            standardMatchImages: true, missingSimulator: false);
        var cm4 = FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "cm4-sim");
        var output = new List<string>();

        await Launcher.PrepareMatchInputsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run,
                images: FixedMatchDocker.StandardMatchImages, requirePlatformReferences: true)),
            _ => Task.CompletedTask,
            plan => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                images: FixedMatchDocker.StandardMatchImages, requirePlatformReferences: true),
            () => false, () => "OK", output.Add, standardMatch: true);

        var displayed = Assert.Single(output, line => line.StartsWith($"  Image {cm4.Service}: ", StringComparison.Ordinal));
        var acquired = Assert.Single(runner.Pulls);
        Assert.Equal(cm4.PlatformReference, acquired);
        Assert.Contains($"  Image {cm4.Service}: {acquired} (", displayed, StringComparison.Ordinal);
    }

    /// <summary>Windows 試合では設定されたタグで不足イメージを取得し、起動に使う参照と解決後のイメージ ID、プラットフォーム、ダイジェストを記録することを確認します。</summary>
    [Fact]
    public async Task WindowsMatchPreparationPullsConfiguredTagsAndRecordsTheResolvedImage()
    {
        var defaults = FixedMatchDocker.ResolveStandardImageSettings(_ => null, allowTagOverrides: true);
        Assert.Equal("latest", defaults.Simulator);
        Assert.Equal("latest", defaults.Cm4);
        Assert.Equal("latest", defaults.GameController);
        Assert.Equal("scenario-develop", defaults.Crane);
        var defaultImages = FixedMatchDocker.CreateConfiguredTagImages(defaults);
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli:latest", defaultImages.Single(image => image.Service == "simulator").Reference);
        Assert.Equal("ghcr.io/ibis-ssl/orion-cm4-sim:latest", defaultImages.Single(image => image.Service == "cm4-sim").Reference);
        Assert.Equal("robocupssl/ssl-game-controller:latest", defaultImages.Single(image => image.Service == "game-controller").Reference);
        Assert.Equal("ghcr.io/ibis-ssl/crane:scenario-develop", defaultImages.Single(image => image.Service == "crane").Reference);
        Assert.Contains("@sha256:", defaultImages.Single(image => image.Service == "transfer-base").Reference, StringComparison.Ordinal);

        var settings = FixedMatchDocker.ResolveStandardImageSettings(key => key switch
        {
            "Testing:Simulator:ImageTag" => "current",
            "Testing:Cm4Sim:ImageTag" => "cm4-current",
            "Testing:Crane:ImageTag" => "scenario-current",
            "Testing:GameController:ImageTag" => "gc-current",
            _ => null
        }, allowTagOverrides: true);
        var images = FixedMatchDocker.CreateConfiguredTagImages(settings);
        var simulator = images.Single(image => image.Service == "simulator");
        var runner = new FixedImageRunner(false, false, false, customImages: images,
            registryInfo: "{\"Mirrors\":[\"http://internal-mirror.invalid\"],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[]}");
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        var output = new List<string>();
        var appHostStarts = 0;

        var engine = await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            async stage => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: images,
                failureStage: stage, useConfiguredTags: true)),
            _ => Task.CompletedTask,
            (approved, attemptId, record) => FixedMatchDocker.AcquireAsync(runner.Run, approved,
                images: images, attemptId: attemptId, recordDiagnostic: record, useConfiguredTags: true),
            () => throw new Exception("Explicit automatic preparation must not require a terminal"),
            () => throw new Exception("Explicit automatic preparation must not read input"), output.Add, diagnostics.Add,
            autoApprove: true);
        appHostStarts++;

        Assert.Equal("engine-id", engine);
        Assert.Equal(1, appHostStarts);
        Assert.Equal(simulator.Reference, Assert.Single(runner.Pulls));
        Assert.DoesNotContain("@sha256:", simulator.Reference, StringComparison.Ordinal);
        Assert.Contains(output, line => line.Contains(simulator.Reference, StringComparison.Ordinal) &&
            line.Contains("configured tag", StringComparison.Ordinal));
        Assert.Contains(output, line => line.Contains("--auto-prepare-missing", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Calls, arguments => arguments.Contains("RegistryConfig", StringComparer.Ordinal));
        Assert.Contains(diagnostics, item => item.Service == simulator.Service && item.Reference == simulator.Reference &&
            item.Stage == FixedMatchDocker.AcquisitionStage.Acquisition && item.Outcome == FixedMatchDocker.AcquisitionOutcome.AcquisitionStarted);

        var temporary = Directory.CreateTempSubdirectory("duck-configured-tag-preflight-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            var stack = new ComposeSimulationStack("configured-tags", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var image in images.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, image.Service, image.Service, image.Reference,
                    isOwner: image.Service == "cm4-sim");
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null,
                buildContext: temporary.FullName);

            var preflight = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing: true);
            var usedSimulator = Assert.Single(preflight.Images, image => image.Service == "simulator");
            Assert.Equal(simulator.Reference, usedSimulator.Reference);
            Assert.Equal("image-id", usedSimulator.DefaultImageId);
            Assert.Equal("linux/amd64", usedSimulator.Platform);
            Assert.Equal("sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", usedSimulator.PlatformDigest);
            Assert.Equal(simulator.Reference, stack.Services.Single(service => service.ServiceName == "simulator").Image);
            Assert.Equal("linux/amd64", stack.Services.Single(service => service.ServiceName == "simulator").Platform);
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>Windows 試合で設定タグの取得に失敗した場合、別の参照で取り直さず AppHost の起動前に中止することを確認します。</summary>
    [Fact]
    public async Task WindowsMatchConfiguredTagPullFailureStopsBeforeAppHostStartup()
    {
        var settings = new FixedMatchDocker.ImageSettings("current", "cm4-current", "scenario-current");
        var images = FixedMatchDocker.CreateConfiguredTagImages(settings);
        var simulator = images.Single(image => image.Service == "simulator");
        var runner = new FixedImageRunner(false, true, false, customImages: images,
            registryInfo: "{\"Mirrors\":[\"http://internal-mirror.invalid\"],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[]}");
        var appHostStarts = 0;

        async Task PrepareAndStartAppHostAsync()
        {
            await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
                async stage => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: images,
                    failureStage: stage, useConfiguredTags: true)),
                _ => Task.CompletedTask,
                (approved, attemptId, record) => FixedMatchDocker.AcquireAsync(runner.Run, approved,
                    images: images, attemptId: attemptId, recordDiagnostic: record, useConfiguredTags: true),
                () => throw new Exception("Explicit automatic preparation must not require a terminal"),
                () => throw new Exception("Explicit automatic preparation must not read input"), _ => { },
                autoApprove: true);
            appHostStarts++;
        }
        var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(PrepareAndStartAppHostAsync);

        Assert.Contains("failed", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(simulator.Reference, Assert.Single(runner.Pulls));
        Assert.DoesNotContain("@sha256:", simulator.Reference, StringComparison.Ordinal);
        Assert.Equal(0, appHostStarts);
        Assert.DoesNotContain(runner.Calls, arguments => arguments.Contains("RegistryConfig", StringComparer.Ordinal));
    }

    /// <summary>サービスをタグ指定で準備する場合も、転送用ベースイメージの固定ダイジェストが一致しなければ拒むことを確認します。</summary>
    [Fact]
    public async Task ConfiguredTagPreparationStillVerifiesThePinnedTransferBaseDigest()
    {
        var images = FixedMatchDocker.CreateConfiguredTagImages(
            FixedMatchDocker.ResolveStandardImageSettings(_ => null, allowTagOverrides: true));
        var runner = new FixedImageRunner(false, false, false, allPresent: true, customImages: images,
            wrongTransferBaseDigest: true);

        var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
            FixedMatchDocker.InspectAsync(runner.Run, images: images, useConfiguredTags: true));

        Assert.Equal(FixedMatchDocker.AcquisitionReasonCode.DockerManifestInvalid, failure.ReasonCode);
        Assert.DoesNotContain("RegistryConfig", runner.Calls.SelectMany(arguments => arguments), StringComparer.Ordinal);
    }

    /// <summary>検証済みの CM4 ヘルパーを再利用し、ソースの変更やマニフェストの破損を検出したときは再構築することを確認します。</summary>
    [Fact]
    public async Task Cm4HelperUsesTheReadOnlyNetworkIsolatedPinnedCraneBuilderAndReusesVerifiedOutput()
    {
        var root = Directory.CreateTempSubdirectory("duck-cm4-helper-");
        try
        {
            await CreateCm4SourceTreeAsync(root.FullName);
            Assert.False(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.Contains(FixedCm4TransportHelper.GetPreparationImages(root.FullName), image => image.Service == "match-build-cm4-helper");
            var builds = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                builds++;
                await WriteBuiltCm4HelperAsync(args, root.FullName, (byte)builds);
                return (0, "", "");
            }

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.DoesNotContain(FixedCm4TransportHelper.GetPreparationImages(root.FullName), image => image.Service == "match-build-cm4-helper");
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var helperPath = Path.Combine(outputDirectory, "cm4-transport-control");
            var manifestPath = helperPath + ".sha256";
            var firstHelper = await File.ReadAllBytesAsync(helperPath);
            var firstManifest = await File.ReadAllBytesAsync(manifestPath);

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.Equal(1, builds);
            await File.AppendAllTextAsync(Path.Combine(root.FullName, "native", "cm4-transport", Cm4SourceNames[0]), "// changed\n");
            Assert.False(FixedCm4TransportHelper.IsPrepared(root.FullName));
            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);

            Assert.Equal(2, builds);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
            var rebuiltHelper = await File.ReadAllBytesAsync(helperPath);
            var rebuiltManifest = await File.ReadAllBytesAsync(manifestPath);
            Assert.False(firstHelper.SequenceEqual(rebuiltHelper));
            Assert.False(firstManifest.SequenceEqual(rebuiltManifest));

            await File.WriteAllTextAsync(manifestPath, "corrupt manifest\n");
            Assert.False(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.Contains(FixedCm4TransportHelper.GetPreparationImages(root.FullName), image => image.Service == "match-build-cm4-helper");
            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.Equal(3, builds);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>CM4 ヘルパーのビルドや配置が失敗しても元の実行ファイルとマニフェストを保持し、再試行で準備できることを確認します。</summary>
    [Fact]
    public async Task Cm4HelperBuildAndPlacementFailuresPreservePriorPairAndAllowRetry()
    {
        var root = Directory.CreateTempSubdirectory("duck-cm4-helper-retry-");
        try
        {
            await CreateCm4SourceTreeAsync(root.FullName);
            var builds = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                builds++;
                await WriteBuiltCm4HelperAsync(args, root.FullName, (byte)builds);
                return (0, "", "");
            }

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var helperPath = Path.Combine(outputDirectory, "cm4-transport-control");
            var manifestPath = helperPath + ".sha256";
            var previousHelper = await File.ReadAllBytesAsync(helperPath);
            var previousManifest = await File.ReadAllBytesAsync(manifestPath);
            await File.AppendAllTextAsync(Path.Combine(root.FullName, "native", "cm4-transport", Cm4SourceNames[0]), "// changed\n");

            var buildError = await Assert.ThrowsAsync<InvalidOperationException>(() => FixedCm4TransportHelper.EnsureAsync(
                root.FullName, _ => Task.FromResult((9, "", "synthetic builder failure"))));
            Assert.Contains("synthetic builder failure", buildError.Message);
            Assert.Equal(previousHelper, await File.ReadAllBytesAsync(helperPath));
            Assert.Equal(previousManifest, await File.ReadAllBytesAsync(manifestPath));

            var placementError = await Assert.ThrowsAsync<IOException>(() => FixedCm4TransportHelper.EnsureAsync(
                root.FullName, Build, (sourcePath, destination, overwrite) =>
                {
                    if (sourcePath.EndsWith("cm4-transport-control.sha256", StringComparison.Ordinal) && destination == manifestPath)
                        throw new IOException("injected manifest placement failure");
                    File.Move(sourcePath, destination, overwrite);
                }));
            Assert.Contains("injected manifest placement failure", placementError.Message);
            Assert.Equal(previousHelper, await File.ReadAllBytesAsync(helperPath));
            Assert.Equal(previousManifest, await File.ReadAllBytesAsync(manifestPath));

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.Equal(3, builds);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>AutoRef エージェントの生成済み JAR を再利用し、再構築の失敗時は元の JAR を残して次の成功時に更新することを確認します。</summary>
    [Fact]
    public async Task AutoRefAgentReusesOutputsAndFailedRebuildKeepsPriorOutputForRetry()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var generated = 0;
            var containerRuns = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Succeed(string[] args)
            {
                containerRuns++;
                Assert.Contains("--pull=never", args);
                Assert.Contains("--platform=linux/amd64", args);
                Assert.Contains("--network=none", args);
                Assert.Contains(FixedAutoRefGameLogAgent.Image, args);
                if (args.Contains("javac"))
                {
                    var sourceMount = args.Single(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) && arg.Contains("/src/"));
                    Assert.EndsWith(",readonly", sourceMount);
                }
                var mount = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) && arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (mount is not null && args.Contains("jar") && args.Contains("--create"))
                {
                    var directory = mount["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), $"jar-{++generated}");
                }
                return (0, "", "");
            }
            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal(5, containerRuns);
            var target = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0", "autoref-game-log-agent.jar");
            var original = await File.ReadAllTextAsync(target);
            Assert.Equal("jar-1", original);

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal(1, generated);
            Assert.Equal(5, containerRuns);
            await File.AppendAllTextAsync(source, "// changed input\n");

            var failed = false;
            async Task<(int ExitCode, string Stdout, string Stderr)> FailOnceAfterPartialOutput(string[] args)
            {
                if (!failed && args.Contains("--create"))
                {
                    failed = true;
                    var mount = args.Single(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) && arg.EndsWith("target=/out", StringComparison.Ordinal));
                    var directory = mount["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), "partial");
                    return (7, "", "simulated package failure");
                }
                return await Succeed(args);
            }
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, FailOnceAfterPartialOutput));
            Assert.Contains("simulated package failure", error.Message);
            Assert.Equal(original, await File.ReadAllTextAsync(target));

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal("jar-2", await File.ReadAllTextAsync(target));
            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal(2, generated);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>点検後に固定ビルダーのイメージが消えた場合は再取得せず、JAR を出力しないまま失敗することを確認します。</summary>
    [Fact]
    public async Task AutoRefAgentStopsIfPinnedBuilderDisappearsAfterPreflight()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-missing-image-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var calls = 0;
            Task<(int ExitCode, string Stdout, string Stderr)> MissingImage(string[] args)
            {
                calls++;
                Assert.Contains("--pull=never", args);
                Assert.Contains(FixedAutoRefGameLogAgent.Image, args);
                return Task.FromResult((125, "", "No such image: pinned AutoRef builder"));
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, MissingImage));

            Assert.Contains("No such image", error.Message);
            Assert.Equal(1, calls);
            Assert.False(File.Exists(Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0", "autoref-game-log-agent.jar")));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>AppHost の出力先にある JAR の更新時刻が新しくても中身が古ければ、検証済みの中間出力で修復し、一時ファイルを残さないことを確認します。</summary>
    [Fact]
    public async Task AutoRefAgentRepairsNewerStaleAppHostJarFromVerifiedIntermediateOutput()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-bin-repair-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                Assert.Contains("--pull=never", args);
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), "verified-jar");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var objJar = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0", "autoref-game-log-agent.jar");
            var binDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0");
            Directory.CreateDirectory(binDirectory);
            var binJar = Path.Combine(binDirectory, "autoref-game-log-agent.jar");
            await File.WriteAllTextAsync(binJar, "older-content-with-newer-time");
            File.SetLastWriteTimeUtc(binJar, DateTime.UtcNow.AddDays(1));

            await FixedAutoRefGameLogAgent.EnsureAppHostOutputAsync(root.FullName);

            Assert.Equal(await File.ReadAllBytesAsync(objJar), await File.ReadAllBytesAsync(binJar));
            Assert.Equal("verified-jar", await File.ReadAllTextAsync(binJar));
            Assert.DoesNotContain(Directory.EnumerateFiles(binDirectory), path => Path.GetFileName(path).StartsWith(".autoref-agent-output-", StringComparison.Ordinal));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>AppHost への JAR の差し替えに失敗すると、元の出力を保持して一時ファイルを片付け、失敗を呼び出し元に返すことを確認します。</summary>
    [Fact]
    public async Task AutoRefAgentStopsAndPreservesBinOutputWhenRepairCannotCommit()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-bin-failure-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), "verified-jar");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var binDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0");
            Directory.CreateDirectory(binDirectory);
            var binJar = Path.Combine(binDirectory, "autoref-game-log-agent.jar");
            await File.WriteAllTextAsync(binJar, "preserved-stale-jar");

            var error = await Assert.ThrowsAsync<IOException>(() => FixedAutoRefGameLogAgent.EnsureAppHostOutputAsync(
                root.FullName, (sourcePath, destination, overwrite) => throw new IOException("injected AppHost output repair failure")));

            Assert.Contains("injected AppHost output repair failure", error.Message);
            Assert.Equal("preserved-stale-jar", await File.ReadAllTextAsync(binJar));
            Assert.DoesNotContain(Directory.EnumerateFiles(binDirectory), path => Path.GetFileName(path).StartsWith(".autoref-agent-output-", StringComparison.Ordinal));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>出力パスが正常なら AppHost のビルド処理を呼び、指定先に AutoRef 用の JAR を書き込めることを確認します。</summary>
    [Fact]
    public async Task AutoRefAppHostBuildValidatesOutputPathsBeforeWriting()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-build-preflight-");
        try
        {
            var buildStarted = false;
            var output = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0",
                "autoref-game-log-agent.jar");

            await FixedAutoRefGameLogAgent.BuildAppHostAsync(root.FullName, () =>
            {
                buildStarted = true;
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                return File.WriteAllTextAsync(output, "apphost-build-output");
            });

            Assert.True(buildStarted);
            Assert.Equal("apphost-build-output", await File.ReadAllTextAsync(output));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>出力先の親ディレクトリや中間出力先がリンクの場合は、AppHost のビルド処理を呼ぶ前に拒むことを確認します。</summary>
    [Theory]
    [InlineData("bin-parent")]
    [InlineData("obj-target")]
    public async Task AutoRefAppHostBuildRejectsLinkedOutputBeforeWriting(string unsafePath)
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-build-link-");
        try
        {
            var linked = unsafePath == "bin-parent"
                ? Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug")
                : Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0",
                    "autoref-game-log-agent.jar");
            var buildStarted = false;
            FileAttributes? Inspect(string path)
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(linked), StringComparison.Ordinal))
                    return unsafePath == "bin-parent"
                        ? FileAttributes.Directory | FileAttributes.ReparsePoint
                        : FileAttributes.ReparsePoint;
                try { return File.GetAttributes(path); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
            }

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => FixedAutoRefGameLogAgent.BuildAppHostAsync(
                root.FullName, () => { buildStarted = true; return Task.CompletedTask; }, Inspect));

            Assert.Contains("link", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(buildStarted);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>AutoRef のマニフェスト配置に失敗すると元の JAR と入力ハッシュを復元し、再試行で更新できることを確認します。</summary>
    [Fact]
    public async Task AutoRefAgentManifestPlacementFailureRestoresThePreviousPairAndAllowsRetry()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-commit-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var generated = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), $"jar-{++generated}");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var target = Path.Combine(outputDirectory, "autoref-game-log-agent.jar");
            var stamp = target + ".inputs.sha256";
            var previousJar = await File.ReadAllBytesAsync(target);
            var previousStamp = await File.ReadAllBytesAsync(stamp);
            await File.AppendAllTextAsync(source, "// changed input\n");

            var error = await Assert.ThrowsAsync<IOException>(() => FixedAutoRefGameLogAgent.EnsureAsync(
                root.FullName, Build, (sourcePath, destination, overwrite) =>
                {
                    if (sourcePath.EndsWith("inputs.sha256", StringComparison.Ordinal) && destination == stamp)
                        throw new IOException("injected manifest move failure");
                    File.Move(sourcePath, destination, overwrite);
                }));

            Assert.Contains("injected manifest move failure", error.Message);
            Assert.Equal(previousJar, await File.ReadAllBytesAsync(target));
            Assert.Equal(previousStamp, await File.ReadAllBytesAsync(stamp));

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            Assert.Equal("jar-3", await File.ReadAllTextAsync(target));
            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            Assert.Equal(3, generated);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>AutoRef の配置失敗後に復元も失敗した場合は、元の JAR と入力ハッシュを退避先に保ち、復旧用のパスを通知することを確認します。</summary>
    [Fact]
    public async Task AutoRefAgentRetainsThePreviousPairAndReportsRecoveryPathWhenRollbackFails()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-recovery-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var generated = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), $"jar-{++generated}");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var target = Path.Combine(outputDirectory, "autoref-game-log-agent.jar");
            var stamp = target + ".inputs.sha256";
            var previousJar = await File.ReadAllBytesAsync(target);
            var previousStamp = await File.ReadAllBytesAsync(stamp);
            await File.AppendAllTextAsync(source, "// changed input\n");

            var error = await Assert.ThrowsAsync<AggregateException>(() => FixedAutoRefGameLogAgent.EnsureAsync(
                root.FullName, Build, (sourcePath, destination, overwrite) =>
                {
                    if (sourcePath.EndsWith("inputs.sha256", StringComparison.Ordinal) && destination == stamp)
                    {
                        File.Delete(target);
                        Directory.CreateDirectory(target);
                        throw new IOException("injected manifest move failure after blocking JAR recovery");
                    }
                    File.Move(sourcePath, destination, overwrite);
                }));

            var recoveryDirectory = Directory.GetDirectories(outputDirectory, ".autoref-agent-*").Single();
            Assert.Contains(recoveryDirectory, error.Message);
            Assert.Contains("injected manifest move failure after blocking JAR recovery", error.Message);
            Assert.Contains("previous.jar", error.Message);
            Assert.Contains("previous.inputs.sha256", error.Message);
            Assert.Equal(previousJar, await File.ReadAllBytesAsync(Path.Combine(recoveryDirectory, "previous.jar")));
            Assert.Equal(previousStamp, await File.ReadAllBytesAsync(Path.Combine(recoveryDirectory, "previous.inputs.sha256")));
            Assert.Equal(previousStamp, await File.ReadAllBytesAsync(stamp));
            Assert.True(Directory.Exists(target));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>標準試合の準備を承認してもイメージ取得が失敗した場合は、取得を一度で打ち切り、起動に進めないことを確認します。</summary>
    [Fact]
    public async Task StandardMatchPullFailureStopsBeforeAppHostStartupAfterOneApproval()
    {
        var runner = new FixedImageRunner(false, true, false, standardMatchImages: true);
        var prompted = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
                requirePlatformReferences: true)),
            _ => Task.CompletedTask,
            plan => FixedMatchDocker.AcquireAsync(runner.Run, plan, images: FixedMatchDocker.StandardMatchImages,
                requirePlatformReferences: true),
            () => false,
            () => { prompted = true; return "OK"; }, _ => { }, standardMatch: true));

        Assert.True(prompted);
        Assert.Single(runner.Pulls);
        Assert.Contains("failed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>初回点検で不足がなくても、再点検で入力の変更が判明した場合は、承認も追加取得も行わず中止することを確認します。</summary>
    [Fact]
    public async Task CompletePlanDriftStopsBeforeStartupWithoutPromptOrAcquisition()
    {
        var runner = new FixedImageRunner(false, false, false, allPresent: true);
        var inspections = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            async () =>
            {
                var docker = await FixedMatchDocker.InspectAsync(runner.Run);
                return inspections++ == 0
                ? new([], docker)
                    : new([], docker with { Engine = "other-engine|linux|amd64|29.9.1|Docker Desktop" });
            },
            _ => throw new Exception("No Proto input is missing"),
            _ => throw new Exception("No Docker image is missing"),
            () => throw new Exception("A complete plan does not require approval"),
            () => throw new Exception("A complete plan does not require input"),
            _ => throw new Exception("A complete plan is not displayed")));

        Assert.Contains("changed during read-only inspection", error.Message);
        Assert.Equal(2, inspections);
        Assert.Empty(runner.Pulls);
    }

    /// <summary>固定イメージのリポジトリ、プラットフォーム、対象マニフェストのダイジェストを照合し、欠落や不一致を拒むことを確認します。</summary>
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

    /// <summary>ループバックの例外設定は許し、ミラーの使用や ghcr.io の安全な通信を無効にする設定を拒むことを確認します。</summary>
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

    /// <summary>Windows 試合では設定したタグで不足分を取得して linux/amd64 を使い、取得失敗や既定プラットフォームの相違があれば中止することを確認します。</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task WindowsTagPreflightUsesConfiguredReferenceAndStopsOnPullFailureOrWrongPlatform(bool mismatch, bool pullFailure, bool wrongDefaultPlatform = false)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-preflight-");
        try
        {
            var settings = FixedMatchDocker.ResolveStandardImageSettings(_ => null, allowTagOverrides: true);
            var configuredImages = FixedMatchDocker.CreateConfiguredTagImages(settings);
            var stack = new ComposeSimulationStack("fixed-preflight", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var image in configuredImages.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, image.Service, image.Service, image.Reference,
                    isOwner: image.Service == "cm4-sim");
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: temporary.FullName);

            var runner = new FixedImageRunner(mismatch, pullFailure, wrongDefaultPlatform, customImages: configuredImages,
                registryInfo: "{\"Mirrors\":[\"http://internal-mirror.invalid\"],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[]}");
            async Task Prepare() => await Launcher.PrepareMatchInputsAsync(
                async () => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: configuredImages, useConfiguredTags: true)),
                _ => Task.CompletedTask, plan => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                    images: configuredImages, useConfiguredTags: true),
                () => false, () => { Assert.Empty(runner.Pulls); return "OK"; }, _ => { });
            if (pullFailure || wrongDefaultPlatform)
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
            var absent = configuredImages.Single(image => image.Service == "simulator");
            Assert.Equal(absent.Reference, Assert.Single(runner.Pulls));
            Assert.Equal(absent.Reference, stack.Services.Single(service => service.ServiceName == "simulator").Image);
            Assert.Equal(5, result.Images.Count);
            Assert.All(stack.Services, service => Assert.Equal("linux/amd64", service.Platform));
            Assert.All(result.Images.Where(image => image.Service != "transfer-base"), image => Assert.DoesNotContain("@sha256:", image.Reference));
            Assert.Equal(mismatch ? "sha256:other" : "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                result.Images.Single(image => image.Service == "crane").PlatformDigest);
            Assert.DoesNotContain(runner.Calls, arguments => arguments.Contains("RegistryConfig", StringComparer.Ordinal));
            Assert.Contains("platform:", stack.RenderYaml());
            Assert.False(stack.PullMissingImages);
            await File.AppendAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), "# changed after inspection\n");
            Assert.Throws<InvalidDataException>(() => stack.RenderYaml());
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>配置済み Dockerfile が元と異なれば、事前準備モードでは取得前に拒み、通常モードではプラットフォーム指定を加えないことを確認します。</summary>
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

    /// <summary>Windows 標準試合では配置済みの定義が新しくてもダイジェストが違えば Compose を起動せず、必要なダイジェストが読めない場合も拒むことを確認します。</summary>
    [Fact]
    public async Task StandardWindowsMatchRejectsNewerPublishedRecipeWithADifferentDigestBeforeCompose()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-windows-match-recipe-");
        try
        {
            var publishPath = Path.Combine(temporary.FullName, "publish");
            Directory.CreateDirectory(publishPath);
            var publishedRecipe = Path.Combine(publishPath, "Dockerfile");
            var sourceRecipe = Path.Combine(temporary.FullName, "Dockerfile");
            await File.WriteAllTextAsync(sourceRecipe, FixedTransferDockerfile);
            await File.WriteAllTextAsync(publishedRecipe, FixedTransferDockerfile.Replace(
                FixedMatchDocker.FixedImages.Single(image => image.Service == "transfer-base").Reference,
                "mcr.microsoft.com/dotnet/runtime@sha256:" + new string('1', 64), StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(sourceRecipe, DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(publishedRecipe, DateTime.UtcNow);
            Assert.True(File.GetLastWriteTimeUtc(publishedRecipe) > File.GetLastWriteTimeUtc(sourceRecipe));

            var stack = new ComposeSimulationStack("windows-match", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext, windowsMatchEngineId: "engine-id");
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            var images = FixedMatchDocker.CreateConfiguredTagImages(FixedMatchDocker.ResolveStandardImageSettings(_ => null));
            foreach (var image in images.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, image.Service, image.Service, image.Reference, isOwner: image.Service == "cm4-sim");
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: publishPath);
            var runner = new FixedImageRunner(false, false, false, allPresent: true, customImages: images);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner, CancellationToken.None));
            Assert.Contains(publishedRecipe, error.Message);

            using var app = builder.Build();
            var owner = new ComposeSimulationStackOwner(stack, runner,
                app.Services.GetRequiredService<ResourceNotificationService>(),
                app.Services.GetRequiredService<ResourceLoggerService>(),
                app.Services.GetRequiredService<IHostApplicationLifetime>());
            var startupError = await Assert.ThrowsAsync<InvalidDataException>(() => owner.StartAsync(CancellationToken.None));
            Assert.Contains(publishedRecipe, startupError.Message);
            Assert.DoesNotContain(runner.Calls, args => args.Contains("compose"));
            Assert.False(File.Exists(stack.ComposeFilePath));

            await File.WriteAllTextAsync(publishedRecipe, FixedTransferDockerfile);
            var classicRunner = new FixedImageRunner(false, false, false, allPresent: true, customImages: images,
                omitPlatformDescriptor: true);
            var classicOwner = new ComposeSimulationStackOwner(stack, classicRunner,
                app.Services.GetRequiredService<ResourceNotificationService>(),
                app.Services.GetRequiredService<ResourceLoggerService>(),
                app.Services.GetRequiredService<IHostApplicationLifetime>());
            var descriptorError = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                // AppHost finishes image preflight before it starts the Compose owner.
                await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", classicRunner, CancellationToken.None);
                await classicOwner.StartAsync(CancellationToken.None);
            });
            Assert.Contains("Descriptor.digest", descriptorError.Message);
            Assert.Contains("linux/amd64", descriptorError.Message);
            Assert.Contains("containerd image store", descriptorError.Message);
            Assert.Contains(classicRunner.Calls, args => args.Contains("--platform") && args.Contains("linux/amd64"));
            Assert.DoesNotContain(classicRunner.Calls, args => args.Contains("compose"));
            Assert.False(File.Exists(stack.ComposeFilePath));

            await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner, CancellationToken.None);
            Assert.All(stack.Services, service => Assert.Equal("linux/amd64", service.Platform));
            var manifest = stack.RenderYaml();
            Assert.Equal(stack.Services.Count, manifest.Split("platform: \"linux/amd64\"", StringSplitOptions.None).Length - 1);
            Assert.Contains("platforms: [\"linux/amd64\"]", manifest);
        }
        finally { temporary.Delete(recursive: true); }
    }

    private sealed class FixedImageRunner(bool mismatch, bool pullFailure, bool wrongDefaultPlatform, bool allPresent = false, bool missingCm4 = false,
        string changeAfterFirstPull = "stable", bool standardMatchImages = false, bool missingSimulator = true,
        string pullOutput = "", string pullError = "", bool failPostPullInspection = false,
        IReadOnlyList<FixedMatchDocker.FixedImage>? customImages = null,
        string registryInfo = "{\"Mirrors\":[],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[\"127.0.0.0/8\"]}",
        bool wrongTransferBaseDigest = false, bool omitPlatformDescriptor = false) : IComposeCommandRunner
    {
        private IReadOnlyList<FixedMatchDocker.FixedImage> Images => customImages ?? (standardMatchImages
            ? FixedMatchDocker.StandardMatchImages
            : FixedMatchDocker.FixedImages);
        public List<string> Pulls { get; } = [];
        public List<string[]> Calls { get; } = [];
        public async Task<(int, string, string)> Run(string[] args)
        {
            var result = await RunAsync("mock", ["--context", FixedMatchDocker.DockerContext, .. args], CancellationToken.None);
            return (result.ExitCode, result.StandardOutput, result.StandardError);
        }

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            ComposeCommandResult Result(int exit, string output = "", string error = "") => new(exit, output, error);
            var reference = arguments[^1];
            Calls.Add(arguments.ToArray());
            if (arguments.Contains("info"))
                return Task.FromResult(reference.Contains("RegistryConfig")
                    ? Result(0, registryInfo)
                    : Result(0, "engine-id|linux|amd64|29.9.1|Docker Desktop"));
            if (arguments.Contains("pull"))
            {
                Pulls.Add(reference);
                return Task.FromResult(pullFailure ? Result(1, error: "synthetic failure") : Result(0, output: pullOutput, error: pullError));
            }
            if (failPostPullInspection && Pulls.Count > 0 && arguments.Contains("image") && reference == Pulls[0])
                return Task.FromResult(Result(1, error: "Authorization: Bearer do-not-log-this"));
            var image = Images.Single(item => item.Reference == reference || item.PinnedReference == reference ||
                item.PinnedReference.Contains('@') && item.PlatformReference == reference);
            var afterFirstPull = Pulls.Count == 1;
            if (afterFirstPull && changeAfterFirstPull == "inspection-failed" && image.Service == "crane")
                return Task.FromResult(Result(1, error: "synthetic inspection failure"));
            var appeared = afterFirstPull && (
                changeAfterFirstPull == "tag-appeared" && image.Service == "simulator" && reference == image.Reference ||
                changeAfterFirstPull == "reference-appeared" && image.Service == "cm4-sim" && reference == image.PinnedReference);
            if ((!allPresent && (missingSimulator && image.Service == "simulator" || missingCm4 && image.Service == "cm4-sim") &&
                !Pulls.Contains(reference) && !appeared) ||
                (afterFirstPull && changeAfterFirstPull == "cached-disappeared" && image.Service == "crane") ||
                (afterFirstPull && changeAfterFirstPull == "cm4-tag-disappeared" && image.Service == "cm4-sim" && reference == image.Reference))
                return Task.FromResult(Result(1, error: $"Error response from daemon: No such image: {reference}"));
            const string configuredDigest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
            var digest = wrongTransferBaseDigest && image.Service == "transfer-base" ? "sha256:other"
                : mismatch && image.Service == "crane" ? "sha256:other"
                : string.IsNullOrWhiteSpace(image.PlatformDigest) ? configuredDigest : image.PlatformDigest;
            var architecture = wrongDefaultPlatform && image.Service == "crane" && !arguments.Contains("--platform") ? "arm64" : "amd64";
            var repoDigests = image.PinnedReference.Contains('@')
                ? $"[\"{image.PinnedReference}\",\"{image.PlatformReference}\"]"
                : $"[\"{image.Reference[..image.Reference.LastIndexOf(':')]}@{configuredDigest}\"]";
            var descriptor = omitPlatformDescriptor && arguments.Contains("--platform", StringComparer.Ordinal)
                ? string.Empty : $",\"Descriptor\":{{\"digest\":\"{digest}\"}}";
            var imageJson = $"{{\"Id\":\"image-id\",\"RepoDigests\":{repoDigests},\"Os\":\"linux\",\"Architecture\":\"{architecture}\"{descriptor}}}";
            return Task.FromResult(Result(0, imageJson));
        }
        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

    /// <summary>Proto の取得元が公式 URL と異なる場合や取得先に既存ファイルがある場合は、取得処理を呼ばずに元のファイルを残すことを確認します。</summary>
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
