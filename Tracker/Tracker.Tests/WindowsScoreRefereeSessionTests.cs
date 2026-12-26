using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;

namespace Tracker.Tests;

/// <summary>固定コンテナ専用の審判読取りを、Docker や UDP の実通信なしで検証します。</summary>
public sealed class WindowsScoreRefereeSessionTests
{
    /// <summary>要求と一致する応答だけを返し、通信エラー後は同じセッションで読み取りを続けないことを確認します。</summary>
    [Theory]
    [InlineData("ok")]
    [InlineData("foreign")]
    [InlineData("invalid")]
    [InlineData("missing-timestamp")]
    [InlineData("invalid-timestamp")]
    [InlineData("out-of-range-timestamp")]
    [InlineData("overlong-timestamp")]
    [InlineData("empty-payload")]
    [InlineData("oversize")]
    [InlineData("disconnect")]
    [InlineData("timeout")]
    public async Task ReadsOnlyTheRequestedPacketAndPoisonsFailedSession(string behavior)
    {
        using var testLimit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var session = await StartSessionAsync(behavior, testLimit.Token);
        if (behavior == "ok")
        {
            var first = await session.ReceiveWithTimestampAsync(testLimit.Token);
            Assert.Equal(new byte[] { 1 }, first.Payload.ToArray());
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(1), first.ReceivedAtUtc);
            Assert.Null(first.TimestampDiagnostic);
            var second = await session.ReceiveWithTimestampAsync(testLimit.Token);
            Assert.Equal(new byte[] { 2 }, second.Payload.ToArray());
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(2), second.ReceivedAtUtc);
            Assert.Equal(new byte[] { 3 }, (await session.ReceiveAsync(testLimit.Token)).ToArray());
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testLimit.Token);
        if (behavior == "timeout") deadline.CancelAfter(TimeSpan.FromMilliseconds(75));
        var error = await Record.ExceptionAsync(async () => { _ = await session.ReceiveAsync(deadline.Token); });
        if (behavior == "timeout") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else if (behavior == "invalid") Assert.IsType<FormatException>(error);
        else if (behavior == "disconnect") Assert.IsType<EndOfStreamException>(error);
        else Assert.IsType<InvalidDataException>(error);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { _ = await session.ReceiveAsync(testLimit.Token); });
    }

    /// <summary>審判の受信 UTC がホスト上の処理時刻ではなく転送元の時刻として観測されることを確認します。</summary>
    [Fact]
    public async Task TimestampedWireReachesTheRefereeCommandSource()
    {
        var referee = new Referee
        {
            PacketTimestamp = 12345,
            Stage = Referee.Types.Stage.NormalSecondHalf,
            Command = Referee.Types.Command.Stop,
            CommandCounter = 7,
            Blue = new() { Name = "Blue", Score = 10 },
            Yellow = new() { Name = "Yellow", Score = 8 },
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var session = await StartSessionAsync("referee", limit.Token, Convert.ToBase64String(referee.ToByteArray()));
        using var source = new UdpRefereeCommandSource(session);
        var observed = await source.WaitForChangeAsync(null, limit.Token);
        Assert.Equal(12345ul, observed.PacketTimestamp);
        Assert.Equal(7u, observed.CommandCounter);
        Assert.Equal(10u, observed.BlueScore);
        Assert.Equal(8u, observed.YellowScore);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(1), observed.ReceivedAtUtc);
        Assert.Null(observed.ReceivedAtUtcDiagnostic);
    }

    /// <summary>時刻付きでも UDP の最大サイズを受け取り、過大な応答だけを拒否することを確認します。</summary>
    [Fact]
    public async Task MaximumTimestampedDatagramFitsTheFrameLimit()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var session = await StartSessionAsync("max-payload", limit.Token);
        var result = await session.ReceiveWithTimestampAsync(limit.Token);
        Assert.Equal(65507, result.Payload.Length);
        Assert.Equal(DateTimeOffset.MaxValue, result.ReceivedAtUtc);
    }

    /// <summary>転送元の時刻付き応答を模擬するプロセスを開始します。</summary>
    private static Task<WindowsScoreRefereeSession> StartSessionAsync(string behavior, CancellationToken token, string? payload = null)
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        var root = bin;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Duck.slnx"))) root = root.Parent;
        var exe = Path.Combine(root!.FullName, "Testing", "Duck.Testing.FakeDockerCli", "bin", bin.Parent!.Name,
            "net10.0", OperatingSystem.IsWindows() ? "Duck.Testing.FakeDockerCli.exe" : "Duck.Testing.FakeDockerCli");
        return WindowsScoreRefereeSession.StartAsync(DockerCliProcess.CreateStartInfo(exe,
            payload is null ? ["score-session", behavior] : ["score-session", behavior, payload]), token);
    }

    /// <summary>未固定の読み取り対象は Docker コマンドを呼ぶ前に拒否することを確認します。</summary>
    [Theory]
    [InlineData(null, "desktop-linux", 64)]
    [InlineData("engine", "other", 64)]
    [InlineData("engine", "desktop-linux", 12)]
    public async Task RejectsUnpinnedTargetsBeforeRunningAnyDockerCommand(string? engine, string context, int length)
    {
        var stack = new ComposeSimulationStack("owned","fixture","unused",context,windowsMatchEngineId: engine);
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsScoreRefereeSession.OpenAsync(stack, null!,
            new string('a',length), CancellationToken.None));
    }
}
