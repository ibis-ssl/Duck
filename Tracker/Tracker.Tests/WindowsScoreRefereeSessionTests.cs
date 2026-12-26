using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>固定コンテナ専用の審判読取りを、Docker や UDP の実通信なしで検証します。</summary>
public sealed class WindowsScoreRefereeSessionTests
{
    /// <summary>要求と一致する応答だけを返し、通信エラー後は同じセッションで読み取りを続けないことを確認します。</summary>
    [Theory]
    [InlineData("ok")]
    [InlineData("foreign")]
    [InlineData("invalid")]
    [InlineData("oversize")]
    [InlineData("disconnect")]
    [InlineData("timeout")]
    public async Task ReadsOnlyTheRequestedPacketAndPoisonsFailedSession(string behavior)
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        var root = bin;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Duck.slnx"))) root = root.Parent;
        var exe = Path.Combine(root!.FullName, "Testing", "Duck.Testing.FakeDockerCli", "bin", bin.Parent!.Name,
            "net10.0", OperatingSystem.IsWindows() ? "Duck.Testing.FakeDockerCli.exe" : "Duck.Testing.FakeDockerCli");
        using var testLimit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var session = await WindowsScoreRefereeSession.StartAsync(
            DockerCliProcess.CreateStartInfo(exe, ["score-session", behavior]), testLimit.Token);
        if (behavior == "ok")
        {
            Assert.Equal(new byte[] { 1 }, (await session.ReceiveAsync(testLimit.Token)).ToArray());
            Assert.Equal(new byte[] { 2 }, (await session.ReceiveAsync(testLimit.Token)).ToArray());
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
