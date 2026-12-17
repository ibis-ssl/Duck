using System.Text.Json;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Google.Protobuf;

namespace Tracker.Tests;

/// <summary>Windows の試合に必要な記録先、受信データの保存内容、失敗時の処理を検証します。</summary>
public sealed class WindowsMatchRecordingTests
{
    /// <summary>記録中断時は受信済みの Vision と審判のデータを未完了ファイルに保存し、完成版を作らずに未受信の入力を示して失敗することを確認します。</summary>
    [Fact]
    public async Task InterruptedRecordingFlushesReceivedPacketsAndFailsForMissingFeeds()
    {
        var directory = Directory.CreateTempSubdirectory("duck-interrupted-match-recording");
        UdpClient[]? receivers = null;
        UdpClient[]? senders = null;
        try
        {
        using var cancellation = new CancellationTokenSource();
        var feeds = new[]
        {
            new WindowsMatchRecording.RecordingFeed("vision", "ssl-vision", new(IPAddress.Loopback, 10020)),
            new WindowsMatchRecording.RecordingFeed("tracker", "ibis", new(IPAddress.Loopback, 11010)),
            new WindowsMatchRecording.RecordingFeed("tracker", "tigers", new(IPAddress.Loopback, 11011)),
            new WindowsMatchRecording.RecordingFeed("tracker", "er-force", new(IPAddress.Loopback, 11012)),
            new WindowsMatchRecording.RecordingFeed("referee", "game-controller", new(IPAddress.Loopback, 11003)),
        };
        receivers = feeds.Select(_ => new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))).ToArray();
        senders = Enumerable.Range(0, 2).Select(_ => new UdpClient(AddressFamily.InterNetwork)).ToArray();
        var received = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        var receiveCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in new[] { "ssl-vision", "game-controller" })
            received[source] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiverIndex = 0;
        var capture = WindowsMatchRecording.CaptureAsync(directory.FullName, IPAddress.Loopback, feeds,
            (_, _) => receivers[receiverIndex++], cancellation.Token,
            feed =>
            {
                var count = receiveCounts.AddOrUpdate(feed.Source, 1, (_, previous) => previous + 1);
                var expected = feed.Source == "ssl-vision" ? 2 : 1;
                if (count >= expected) received.GetValueOrDefault(feed.Source)?.TrySetResult();
            });
        var vision = new SSL_WrapperPacket { Detection = new SSL_DetectionFrame { CameraId = 2, FrameNumber = 101 } }.ToByteArray();
        var secondCamera = new SSL_WrapperPacket { Detection = new SSL_DetectionFrame { CameraId = 5, FrameNumber = 202 } }.ToByteArray();
        var referee = new Referee { CommandCounter = 7 }.ToByteArray();
        await senders[0].SendAsync(vision, vision.Length, new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)receivers[0].Client.LocalEndPoint!).Port));
        await senders[0].SendAsync(secondCamera, secondCamera.Length, new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)receivers[0].Client.LocalEndPoint!).Port));
        await senders[1].SendAsync(referee, referee.Length, new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)receivers[4].Client.LocalEndPoint!).Port));
        await Task.WhenAll(received.Values.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        var error = await Assert.ThrowsAsync<WindowsMatchRecordingException>(() => capture);

        Assert.Contains("no packets were received from: tracker/ibis, tracker/tigers, tracker/er-force", error.InnerException!.Message, StringComparison.Ordinal);
        var partial = Path.Combine(directory.FullName, "match-capture.jsonl.partial");
        Assert.True(File.Exists(partial));
        Assert.False(File.Exists(Path.Combine(directory.FullName, "match-capture.jsonl")));
        var rows = File.ReadAllLines(partial).Select(line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var visionRows = rows.Where(row => row.RootElement.TryGetProperty("kind", out var kind) && kind.GetString() == "vision").ToArray();
            Assert.Equal(2, visionRows.Length);
            Assert.Equal(new[] { 2u, 5u }, visionRows.Select(row => row.RootElement.GetProperty("cameraId").GetUInt32()).ToArray());
            Assert.Equal(new[] { 101u, 202u }, visionRows.Select(row => row.RootElement.GetProperty("frame").GetUInt32()).ToArray());
            Assert.Equal(Convert.ToBase64String(vision), visionRows[0].RootElement.GetProperty("payloadBase64").GetString());
            Assert.Equal(Convert.ToBase64String(secondCamera), visionRows[1].RootElement.GetProperty("payloadBase64").GetString());
            var refereeRow = Assert.Single(rows.Where(row => row.RootElement.TryGetProperty("source", out var source) && source.GetString() == "game-controller"));
            Assert.Equal(Convert.ToBase64String(referee), refereeRow.RootElement.GetProperty("payloadBase64").GetString());
            var stop = Assert.Single(rows.Where(row => row.RootElement.TryGetProperty("kind", out var kind) && kind.GetString() == "observer_stopped"));
            Assert.False(stop.RootElement.GetProperty("allReceived").GetBoolean());
            Assert.Equal(0, stop.RootElement.GetProperty("counts")[1].GetProperty("count").GetInt64());
        }
        finally
        {
            foreach (var row in rows) row.Dispose();
        }
        }
        finally
        {
            if (senders is not null) foreach (var sender in senders) sender.Dispose();
            if (receivers is not null) foreach (var receiver in receivers) receiver.Dispose();
            directory.Delete(recursive: true);
        }
    }

    /// <summary>必須の記録に失敗すると UDP 転送をキャンセルし、記録に失敗した元の原因を保持して通知することを確認します。</summary>
    [Fact]
    public async Task RequiredRecordingFailureStopsUdpTransferAndFailsTheProcessPath()
    {
        using var stopping = new CancellationTokenSource();
        var transferCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryRecordingFailure = new IOException("recording disk failure");
        var recording = Task.FromException(new WindowsMatchRecordingException("required capture failed", primaryRecordingFailure));

        var error = await Assert.ThrowsAsync<AggregateException>(() => WindowsMatchRecording.RunRequiredWithTransferAsync(
            recording,
            async token =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    transferCanceled.TrySetResult();
                    throw;
                }
            },
            stopping));

        Assert.True(transferCanceled.Task.IsCompleted);
        Assert.Contains(error.InnerExceptions, exception => exception is WindowsMatchRecordingException recordingError &&
            recordingError.InnerException == primaryRecordingFailure);
    }

    /// <summary>記録先のディレクトリを作成し、環境変数と書き込み可能なマウントの両方で同じ記録先を指定することを確認します。</summary>
    [Fact]
    public void StandardWindowsMatchRecordingSetupCreatesRequiredBindAndEnvironment()
    {
        var directory = Directory.CreateTempSubdirectory("duck-required-match-recording");
        try
        {
        var captureDirectory = Path.Combine(directory.FullName, "recording");

        var setup = WindowsDevelopmentMatchInputs.PrepareRecording(captureDirectory);

        Assert.True(Directory.Exists(captureDirectory));
        Assert.Equal("/recording", Assert.Single(setup.Environment).Value);
        Assert.Equal(UdpTransfer.WindowsMatchRecordingDirectoryVariable, Assert.Single(setup.Environment).Key);
        var mount = Assert.Single(setup.Mounts);
        Assert.Equal(captureDirectory, mount.Source);
        Assert.Equal("/recording", mount.Target);
        Assert.False(mount.ReadOnly);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>記録先の作成に失敗すると、入出力エラーを原因として残し、記録が必須であると示して準備を中止することを確認します。</summary>
    [Fact]
    public void StandardWindowsMatchRecordingDirectoryFailureStopsPreparationAndKeepsCause()
    {
        var directory = Directory.CreateTempSubdirectory("duck-required-match-recording-error");
        try
        {
        var file = Path.Combine(directory.FullName, "not-a-directory");
        File.WriteAllText(file, "block");

        var error = Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatchInputs.PrepareRecording(Path.Combine(file, "recording")));

        Assert.Contains("recording is required", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsAssignableFrom<IOException>(error.InnerException);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>既定の記録対象が Vision・3つのトラッカー・審判の5系統で、種別・送信元・ポートが対応することを確認します。</summary>
    [Fact]
    public void DefaultWindowsRecordingListIncludesAllFiveFeedEndpoints()
    {
        Assert.Equal(new[]
        {
            ("vision", "ssl-vision", 10020),
            ("tracker", "ibis", 11010),
            ("tracker", "tigers", 11011),
            ("tracker", "er-force", 11012),
            ("referee", "game-controller", 11003),
        }, WindowsMatchRecording.Feeds.Select(feed => (feed.Kind, feed.Source, feed.Endpoint.Port)));
    }

    /// <summary>各トラッカーで同じ青チームのロボットを記録しても、送信元、受信時刻、元のデータ、チームと向きを保持することを確認します。</summary>
    [Theory]
    [InlineData("ibis")]
    [InlineData("tigers")]
    [InlineData("er-force")]
    public void SameTeamIdInDifferentFeedsKeepsItsSourceAndMeasuredPose(string source)
    {
        var feed = WindowsMatchRecording.Feeds.Single(f => f.Source == source);
        var frame = new TrackedFrame { FrameNumber = 25 };
        frame.Robots.Add(new TrackedRobot
        {
            RobotId = new RobotId { Team = Team.Blue, Id = 3 },
            Pos = new Vector2 { X = -0.5f, Y = 0.75f },
            Orientation = -1.25f,
        });
        var packet = new TrackerWrapperPacket { TrackedFrame = frame };
        var bytes = packet.ToByteArray();
        var utc = new DateTimeOffset(2026, 12, 12, 1, 0, 0, TimeSpan.Zero);
        var json = JsonSerializer.SerializeToElement(WindowsMatchRecording.Decode(feed, bytes, utc));
        Assert.Equal(source, json.GetProperty("source").GetString());
        Assert.Equal(utc, json.GetProperty("receivedUtc").GetDateTimeOffset());
        Assert.Equal(Convert.ToBase64String(bytes), json.GetProperty("payloadBase64").GetString());
        var pose = Assert.Single(json.GetProperty("robots").EnumerateArray());
        Assert.Equal("Blue", pose.GetProperty("team").GetString());
        Assert.Equal(-1.25f, pose.GetProperty("orientation").GetSingle());
    }

    /// <summary>解析できないデータは元のバイト列を保持し、ロボットの一覧を作らずに未解析として記録することを確認します。</summary>
    [Fact]
    public void InvalidDatagramIsPreservedWithoutCreatingAReplayFrame()
    {
        var packet = new byte[] { 0xFF };
        var feed = WindowsMatchRecording.Feeds.Single(f => f.Source == "tigers");
        var json = JsonSerializer.SerializeToElement(WindowsMatchRecording.Decode(feed, packet, DateTimeOffset.UnixEpoch));
        Assert.Equal("tracker_unparsed", json.GetProperty("kind").GetString());
        Assert.Equal(Convert.ToBase64String(packet), json.GetProperty("payloadBase64").GetString());
        Assert.False(json.TryGetProperty("robots", out _));
    }
}
