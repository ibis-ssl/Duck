using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Google.Protobuf;
using System.Text.Json;
using Duck.Testing.RefereeDriver;

namespace Duck.Testing.RefereeDriver.Hosting;

internal interface ISimulatorBallControlClient
{
    Task SendBallToPositionAsync(float x, float y, CancellationToken cancellationToken);
    Task<SimulatorSetupDispatchReceipt> SendInitialOwnHalfSetupAsync(
        bool blueTeamOnPositiveHalf,
        CancellationToken sendCancellationToken,
        CancellationToken observationCancellationToken);
    Task<SimulatorResponseObservation?> CompleteInitialSetupObservationAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<SimulatorResponseObservation?>(null);
}

internal sealed class SimulatorBallControlClient(
    IPEndPoint? controlEndpoint = null,
    TimeSpan? responseObservationTimeout = null,
    TimeProvider? responseObservationClock = null) : ISimulatorBallControlClient
{
    internal const string SimulatorResourceHost = "simulator";
    internal const int DefaultControlPort = 10300;
    private InitialSetupResponseCapture? initialSetupResponse;
    private string? initialSetupDestinationIp;
    private int? initialSetupDestinationPort;
    private DateTimeOffset? initialSetupSendStartedAtUtc;
    private DateTimeOffset? initialSetupSendCompletedAtUtc;
    private int? initialSetupSentDatagramBytes;
    private string? initialSetupSentDatagramSha256;
    private string? initialSetupRequestId;

    internal static byte[] CreateBallPlacementCommand(float x, float y) =>
        BallPlacementFixtureCore.CreateBallPlacementCommand(x, y);

    internal static byte[] CreateInitialOwnHalfSetupCommand(bool blueTeamOnPositiveHalf) =>
        SimulatorKickoffFixture.CreateOwnHalfSetupCommand(blueTeamOnPositiveHalf);

    public async Task SendBallToPositionAsync(float x, float y, CancellationToken cancellationToken)
    {
        await SendCommandAsync(CreateBallPlacementCommand(x, y), cancellationToken).ConfigureAwait(false);
    }

    public async Task<SimulatorSetupDispatchReceipt> SendInitialOwnHalfSetupAsync(
        bool blueTeamOnPositiveHalf,
        CancellationToken sendCancellationToken,
        CancellationToken observationCancellationToken)
    {
        if (initialSetupResponse is not null)
            throw new InvalidOperationException("The initial simulator setup has already been sent.");
        var endpoint = await ResolveControlEndpointAsync(sendCancellationToken).ConfigureAwait(false);
        var client = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        initialSetupDestinationIp = endpoint.Address.ToString();
        initialSetupDestinationPort = endpoint.Port;
        var requestId = Guid.NewGuid().ToString("N");
        initialSetupRequestId = requestId;
        var payload = CreateInitialOwnHalfSetupCommand(blueTeamOnPositiveHalf);
        var sendCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        initialSetupResponse = new(client, endpoint, responseObservationTimeout ?? TimeSpan.FromSeconds(5),
            observationCancellationToken, sendCompleted.Task, responseObservationClock);
        try
        {
            try
            {
                var sendStartedAtUtc = DateTimeOffset.UtcNow;
                initialSetupSendStartedAtUtc = sendStartedAtUtc;
                var sentDatagramBytes = await client.SendAsync(payload, endpoint, sendCancellationToken)
                    .ConfigureAwait(false);
                var sentDatagramSha256 = Convert.ToHexString(SHA256.HashData(payload));
                var sendCompletedAtUtc = DateTimeOffset.UtcNow;
                initialSetupSentDatagramBytes = sentDatagramBytes;
                initialSetupSentDatagramSha256 = sentDatagramSha256;
                initialSetupSendCompletedAtUtc = sendCompletedAtUtc;
                sendCompleted.TrySetResult();
                return new SimulatorSetupDispatchReceipt(
                    requestId,
                    endpoint.Address.ToString(),
                    endpoint.Port,
                    sentDatagramBytes,
                    sentDatagramSha256,
                    sendStartedAtUtc,
                    sendCompletedAtUtc);
            }
            finally
            {
                // Release socket ownership before failure cleanup can await the observer.
                sendCompleted.TrySetResult();
            }
        }
        catch
        {
            await initialSetupResponse.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<SimulatorResponseObservation?> CompleteInitialSetupObservationAsync(
        CancellationToken cancellationToken = default)
    {
        // The observer's lifetime was fixed at dispatch time and is controlled by the
        // app-host shutdown token, not by a later HTTP observation request.
        _ = cancellationToken;
        if (initialSetupResponse is null)
            return null;
        // Let the bounded observer see a SimulatorResponse or its deadline before
        // disposing it. Calling this immediately after SendInitialOwnHalfSetupAsync
        // must not cancel the receive that the setup operation just started.
        SimulatorResponseObservation response;
        try
        {
            response = await initialSetupResponse.Observation.ConfigureAwait(false);
        }
        finally
        {
            await initialSetupResponse.DisposeAsync().ConfigureAwait(false);
        }
        return response with
        {
            DestinationIp = initialSetupDestinationIp,
            DestinationPort = initialSetupDestinationPort,
            SendStartedAtUtc = initialSetupSendStartedAtUtc,
            SendCompletedAtUtc = initialSetupSendCompletedAtUtc,
            SentDatagramBytes = initialSetupSentDatagramBytes,
            SentDatagramSha256 = initialSetupSentDatagramSha256,
            RequestId = initialSetupRequestId,
        };
    }

    private async Task<IPEndPoint> ResolveControlEndpointAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (controlEndpoint is not null)
            return controlEndpoint;
        var addresses = await Dns.GetHostAddressesAsync(SimulatorResourceHost, cancellationToken).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException($"Simulator resource '{SimulatorResourceHost}' did not resolve to IPv4.");
        return new IPEndPoint(address, DefaultControlPort);
    }

    private async Task SendCommandAsync(byte[] payload, CancellationToken cancellationToken)
    {
        var endpoint = await ResolveControlEndpointAsync(cancellationToken).ConfigureAwait(false);
        using var client = new UdpClient(AddressFamily.InterNetwork);
        await client.SendAsync(payload, endpoint, cancellationToken)
            .ConfigureAwait(false);
    }
}

internal sealed class SimulatorBallPlacementFixture : BallPlacementFixtureCore
{
    internal SimulatorBallPlacementFixture(
        RefereeDriverFixture driver, IMatchControllerReadinessProbe readinessProbe,
        ISimulatorBallControlClient simulator, MatchParticipantResourceEvidence expectedSimulator,
        RefereeCommandSnapshot baselineSnapshot)
        : this(driver, new SimulatorIdentityProbe(readinessProbe, expectedSimulator), simulator,
            expectedSimulator, baselineSnapshot) { }

    private SimulatorBallPlacementFixture(
        RefereeDriverFixture driver, SimulatorIdentityProbe identity, ISimulatorBallControlClient simulator,
        MatchParticipantResourceEvidence expectedSimulator, RefereeCommandSnapshot baselineSnapshot)
        : base(driver, identity.IsCurrentSimulatorAsync, identity.WaitForFreshCurrentSimulatorAsync,
            simulator.SendBallToPositionAsync,
            async (blue, token) => { await simulator.SendInitialOwnHalfSetupAsync(blue, token, token).ConfigureAwait(false); },
            expectedSimulator.ContainerId, expectedSimulator.RunId, baselineSnapshot,
            BallPlacementModes.ExistingHost, includeOtherFixtures: true) { }

    private sealed class SimulatorIdentityProbe(IMatchControllerReadinessProbe readinessProbe,
        MatchParticipantResourceEvidence expectedSimulator)
    {
        internal async Task<bool> IsCurrentSimulatorAsync(CancellationToken cancellationToken)
        {
            var evidence = await readinessProbe.ReadCurrentParticipantEvidenceAsync(cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            return IsCurrentSimulatorEvidence(evidence, now);
        }

        internal async Task<bool> WaitForFreshCurrentSimulatorAsync(CancellationToken cancellationToken)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                var evidence = await readinessProbe.ReadCurrentParticipantEvidenceAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!HasCurrentSimulatorIdentity(evidence))
                    return false;

                var now = DateTimeOffset.UtcNow;
                if (IsFreshSimulatorEvidence(evidence!, now))
                    return true;
                if (now >= deadline)
                    return false;

                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            }
        }

        private bool IsCurrentSimulatorEvidence(MatchParticipantStatusEvidence? evidence, DateTimeOffset now) =>
            HasCurrentSimulatorIdentity(evidence) && IsFreshSimulatorEvidence(evidence!, now);

        private bool HasCurrentSimulatorIdentity(MatchParticipantStatusEvidence? evidence)
        {
            var current = evidence?.Resources.SingleOrDefault(resource => resource.ResourceId == "simulator");
            return IsFullContainerId(expectedSimulator.ContainerId) && current is not null &&
                string.Equals(current.State, "Running", StringComparison.Ordinal) &&
                !string.Equals(current.HealthStatus, "Unhealthy", StringComparison.OrdinalIgnoreCase) &&
                current.CurrentResourceId == expectedSimulator.CurrentResourceId &&
                current.ContainerId == expectedSimulator.ContainerId && current.RunId == expectedSimulator.RunId;
        }

        private static bool IsFreshSimulatorEvidence(MatchParticipantStatusEvidence evidence, DateTimeOffset now) =>
            now - evidence.ObservedAtUtc <= TimeSpan.FromSeconds(2) &&
            evidence.ObservedAtUtc <= now + TimeSpan.FromSeconds(1);

        private static bool IsFullContainerId(string? containerId) => containerId is { Length: 64 } &&
            containerId.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    }
}
