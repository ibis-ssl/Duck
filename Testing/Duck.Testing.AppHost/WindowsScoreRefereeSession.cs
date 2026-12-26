using System.Diagnostics;
using System.Text;
using Duck.Testing.RefereeDriver;

namespace Duck.Testing.AppHost;

/// <summary>所有を確認した試合専用中継で読取プロセスを一度開き、各要求の後に受信した審判パケットだけを返します。</summary>
internal sealed class WindowsScoreRefereeSession : IRefereePacketReceiver, IRefereeTimestampedPacketReceiver, IAsyncDisposable
{
    // The command is constant. The shell treats the nonce only as printf data.
    internal const string RequestLoop = """
        printf 'ready\n'
        while IFS= read -r nonce; do
          packet=$(dotnet /app/Duck.Testing.DevelopmentUdpTransfer.dll --observe referee) || exit 1
          printf '%s %s\n' "$nonce" "$packet" || exit 1
        done
        """;
    private readonly Process process;
    private readonly Task drainErrors;
    private int reading;
    private bool failed;

    private WindowsScoreRefereeSession(Process process)
    {
        this.process = process;
        process.StandardInput.NewLine = "\n";
        drainErrors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    /// <summary>検証済み Docker コンテキストと完全長の中継コンテナ ID に限定して、読み取り専用の経路を開きます。</summary>
    internal static async Task<WindowsScoreRefereeSession> OpenAsync(ComposeSimulationStack stack,
        IComposeCommandRunner runner, string transferId, CancellationToken token)
    {
        if (stack.WindowsMatchEngineId is null || stack.DockerContextName != FixedMatchDocker.DockerContext ||
            transferId.Length != 64 || !transferId.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("A verified Windows match engine and full transfer container ID are required.");
        await stack.VerifyWindowsMatchEngineAsync(runner, token);
        var info = DockerCliProcess.CreateStartInfo(stack.DockerExecutable,
            ["--context", stack.DockerContextName, "exec", "-i", transferId, "sh", "-c", RequestLoop]);
        return await StartAsync(info, token);
    }

    /// <summary>標準入出力を使い、準備完了を確認してからセッションを渡します。</summary>
    internal static async Task<WindowsScoreRefereeSession> StartAsync(ProcessStartInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        info.RedirectStandardInput = true;
        info.StandardInputEncoding = new UTF8Encoding(false);
        var process = Process.Start(info) ?? throw new IOException("The referee reader did not start.");
        var session = new WindowsScoreRefereeSession(process);
        try
        {
            if (await session.ReadLineAsync(5, token) != "ready")
                throw new InvalidDataException("The referee reader did not confirm readiness.");
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>一件だけ要求し、同じ要求 ID の応答を返します。取消・切断・壊れた応答後は再利用しません。</summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) =>
        (await ReceiveWithTimestampAsync(token)).Payload;

    /// <summary>要求と一致する応答から Linux の受信 UTC と審判パケットを読み取ります。</summary>
    public async ValueTask<RefereePacketReceiveResult> ReceiveWithTimestampAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref reading, 1) != 0)
            throw new InvalidOperationException("Another referee read is in progress.");
        try
        {
            if (failed) throw new InvalidOperationException("The referee reader is unavailable.");
            var nonce = Guid.NewGuid().ToString("N");
            await process.StandardInput.WriteLineAsync(nonce.AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            // 要求 ID と空白、19桁以内の UTC ticks と区切り、UDP 最大長の Base64。
            var line = await ReadLineAsync(33 + 19 + 1 + 87344, token);
            token.ThrowIfCancellationRequested();
            if (!line.StartsWith(nonce + " ", StringComparison.Ordinal) ||
                line.Length <= 33)
                throw new InvalidDataException("The referee reader returned no matching datagram.");
            if (line.IndexOf(':', 33) - 33 > 19)
                throw new InvalidDataException("The referee reader returned timestamp_invalid.");
            var decoded = ComposeMatchUdp.DecodeRefereeObservation(line[33..]);
            if (decoded.ReceivedAtUtc is null)
                throw new InvalidDataException($"The referee reader returned {decoded.TimestampDiagnostic}.");
            if (decoded.Payload.Length is 0 or > 65507)
                throw new InvalidDataException("The referee reader returned an invalid UDP length.");
            return decoded;
        }
        catch
        {
            failed = true;
            throw;
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    /// <summary>上限内の一行だけを読み取り、切断、長さ超過、余分な応答を拒否します。</summary>
    /// <param name="limit">改行の手前までの最大文字数。</param>
    /// <param name="token">読み取りを取り消すトークン。</param>
    /// <returns>改行を除いた応答。</returns>
    private async Task<string> ReadLineAsync(int limit, CancellationToken token)
    {
        var buffer = new char[Math.Min(limit + 1, 4096)];
        var result = new StringBuilder();
        while (true)
        {
            var count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), token);
            if (count == 0) throw new EndOfStreamException("The referee reader disconnected.");
            var end = Array.IndexOf(buffer, '\n', 0, count);
            var length = end < 0 ? count : end;
            if (result.Length + length > limit || (end >= 0 && end != count - 1))
                throw new InvalidDataException("The referee reader returned an invalid frame.");
            result.Append(buffer, 0, length);
            if (end >= 0) return result.ToString();
        }
    }

    /// <summary>入力を閉じて読み取りを終了し、応答しない場合はこのセッションのホストプロセスだけを停止します。</summary>
    public async ValueTask DisposeAsync()
    {
        failed = true;
        try
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
            await drainErrors;
        }
        finally { process.Dispose(); }
    }
}
