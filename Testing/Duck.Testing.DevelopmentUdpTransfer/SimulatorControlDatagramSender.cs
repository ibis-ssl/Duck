using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Duck.Testing.DevelopmentUdpTransfer;

public sealed record SimulatorControlSendEvidence(
    string Result,
    DateTimeOffset? SendStartedAtUtc,
    DateTimeOffset? SendReturnedAtUtc,
    int? SentBytes,
    string? ErrorType)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DockerExitCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DockerStandardError { get; init; }

    // Helper-local elapsed values only: the Windows host and Linux container clocks
    // are not compared. These fields explain the bounded goal-center dispatch path.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GoalCenterPermissionWaitMilliseconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GoalCenterParentBudgetMilliseconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GoalCenterEffectiveBudgetMilliseconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GoalCenterRefereeWaitMilliseconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GoalCenterUdpSendProcessingMilliseconds { get; init; }
}

/// <summary>Captures timestamps at the actual Simulator UDP send call.</summary>
public static class SimulatorControlDatagramSender
{
    public const string EvidenceSendOption = "--send-simulator-control-with-evidence";

    public static async Task<SimulatorControlSendEvidence> SendAsync(
        byte[] datagram, IPEndPoint endpoint, CancellationToken cancellationToken = default)
        => await SendAsync(datagram, endpoint, cancellationToken, null).ConfigureAwait(false);

    internal static async Task<SimulatorControlSendEvidence> SendAsync(
        byte[] datagram, IPEndPoint endpoint, CancellationToken cancellationToken,
        Func<SimulatorControlSendEvidence?>? beforeSend)
    {
        ArgumentNullException.ThrowIfNull(datagram);
        ArgumentNullException.ThrowIfNull(endpoint);

        using var sender = new UdpClient(AddressFamily.InterNetwork);
        cancellationToken.ThrowIfCancellationRequested();
        if (beforeSend?.Invoke() is { } rejected)
            return rejected;
        var startedAtUtc = DateTimeOffset.UtcNow;
        var sentBytes = await sender.SendAsync(datagram, endpoint, cancellationToken).ConfigureAwait(false);
        return new("local_send_completed", startedAtUtc, DateTimeOffset.UtcNow, sentBytes, null);
    }

    public static void WriteEvidenceBestEffort(TextWriter output, SimulatorControlSendEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(evidence);
        try
        {
            output.WriteLine(JsonSerializer.Serialize(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The UDP result is already fixed; a broken stdout must not change it.
        }
    }
}
