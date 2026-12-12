using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.DevelopmentUdpTransfer;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class WindowsDevelopmentMatchTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MatchPlacementConfigurationGatesBothDispatchPaths(bool goal, bool official)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Testing:WindowsMatch:GoalCenterPlacement"] = goal.ToString(),
            ["Testing:WindowsMatch:OfficialBallPlacement"] = official.ToString(),
        }).Build();
        var modes = WindowsDevelopmentMatch.ReadPlacementSettings(configuration, true);
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 3,
            "Crane", Referee.Types.Stage.NormalFirstHalf, 200, BlueTeamName: "TIGERs", SourceIdentifier: "gc",
            NextCommand: Referee.Types.Command.DirectFreeYellow, DesignatedPositionX: 1000, DesignatedPositionY: 2000) { OfficialPlacementEventId = "out-1" };
        const string half = "NORMAL_FIRST_HALF";
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
            Stage: half, NextCommand: "DIRECT", NextCommandForTeam: "YELLOW", BlueScore: 0, YellowScore: 0,
            PlacementX: 1, PlacementY: 2, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW",
            BlueTeamName: "TIGERs", YellowTeamName: "Crane");
        var sample = new RefereeLifecycleObservation(1, udp, "BallPlacement", "BallPlacement", api.Stage, null, api);
        var current = new GameControllerContinuationState("BallPlacement", "BallPlacement", half, null, [],
            "DIRECT", "YELLOW", 0, 0, 1, 2);
        var officialSends = 0;
        var goalDispatchCalls = 0;
        var placement = new WindowsOfficialOutPlacement(udp, _ => Task.FromResult("transfer"),
            _ => Task.FromResult<GameControllerContinuationState?>(current),
            (_, _) => Task.FromResult(sample with { RequestSequence = 2, Udp = udp with { PacketTimestamp = 201 } }),
            (_, bytes, _) =>
            {
                officialSends++;
                return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed", null, null, bytes.Length, null));
            }, "run-test", new RecordingLogger<WindowsOfficialOutPlacement>(), new WindowsMatchMcapArchiveEvidence());
        await WindowsDevelopmentMatch.ObserveMatchPlacementsAsync(sample, modes.Official ? placement : null,
            modes.Goal, (_, _) => { Assert.Equal(official ? 1 : 0, officialSends); goalDispatchCalls++; return Task.CompletedTask; }, CancellationToken.None);
        Assert.Equal(official ? 1 : 0, officialSends);
        Assert.Equal(goal ? 1 : 0, goalDispatchCalls);
    }

    [Theory]
    [InlineData("official", true)]
    [InlineData("goal_center_disabled_without_vision", true)]
    [InlineData("goal_line_corner", true)]
    [InlineData("goal_line_goal_kick", true)]
    [InlineData("goal_line_other_assigned_team", true)]
    [InlineData("goal_line_team_mismatch", false)]
    [InlineData("goal_line_scored_goal", true)]
    [InlineData("goal_line_type_mismatch", true)]
    [InlineData("goal_line_old_episode", true)]
    [InlineData("goal_line_penalty", false)]
    [InlineData("goal_line_other_match", false)]
    [InlineData("goal_line_wrong_restart_team", false)]
    [InlineData("goal_line_missing_location", true)]
    [InlineData("goal_line_position_mismatch", false)]
    [InlineData("keeper_held_ball", true)]
    [InlineData("placement_failed_handoff", true)]
    [InlineData("same_episode_new_udp", true)]
    [InlineData("mismatched_touch_line_type", true)]
    [InlineData("double_touch", true)]
    [InlineData("double_touch_send_failure", true)]
    [InlineData("double_touch_docker_exec_failure", true)]
    [InlineData("double_touch_wrong_position", false)]
    [InlineData("interference_appended", true)]
    [InlineData("too_fast_in_stop_appended", true)]
    [InlineData("earlier_episode_with_too_fast_in_stop", true)]
    [InlineData("earlier_episode_with_interference", true)]
    [InlineData("no_touch_line_event", false)]
    [InlineData("wrong_source", false)]
    [InlineData("wrong_teams", false)]
    [InlineData("wrong_position", false)]
    [InlineData("stale_gc", false)]
    [InlineData("resumed_during_ownership_check", false)]
    [InlineData("resumed_before_final_observation", false)]
    [InlineData("new_episode_during_ownership_check", false)]
    [InlineData("no_new_udp_packet", false)]
    [InlineData("post_game_with_placement", false)]
    [InlineData("same_counter_target_changed", false)]
    [InlineData("same_counter_team_changed", false)]
    [InlineData("source_changed_in_recheck", false)]
    [InlineData("stop_in_recheck", false)]
    [InlineData("post_game_in_recheck", false)]
    [InlineData("new_target_after_dispatch", true)]
    [InlineData("new_team_after_dispatch", true)]
    [InlineData("half_changed_during_ownership_check", false)]
    [InlineData("penalty_next", false)]
    [InlineData("official_before_penalty", true)]
    [InlineData("shootout_placement", false)]
    public async Task StandardWindowsOutPlacementSendsOnlyOneBallToTheOfficialPosition(string scenario, bool expected)
    {
        const string half = "NORMAL_FIRST_HALF";
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 2,
            "Crane", Referee.Types.Stage.NormalFirstHalf, 200, BlueTeamName: "TIGERs", SourceIdentifier: "gc");
        var udp = initial with
        {
            Command = Referee.Types.Command.BallPlacementYellow, CommandCounter = 3, PacketTimestamp = 210,
            NextCommand = Referee.Types.Command.DirectFreeYellow, DesignatedPositionX = 1000, DesignatedPositionY = 2000,
            OfficialPlacementEventId = "out-1",
        };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
            Stage: half, NextCommand: "DIRECT", NextCommandForTeam: "YELLOW", BlueScore: 0, YellowScore: 0,
            PlacementX: 1, PlacementY: 2, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW",
            BlueTeamName: "TIGERs", YellowTeamName: "Crane");
        var current = new GameControllerContinuationState("BallPlacement", "BallPlacement", half, null, [],
            "DIRECT", "YELLOW", 0, 0, 1, 2);
        if (scenario is "interference_appended" or "earlier_episode_with_interference" or
            "too_fast_in_stop_appended" or "earlier_episode_with_too_fast_in_stop" or "mismatched_touch_line_type")
        {
            var referee = new Referee { Command = udp.Command, CommandCounter = udp.CommandCounter,
                NextCommand = udp.NextCommand!.Value, DesignatedPosition = new() { X = 1000, Y = 2000 } };
            var touchLine = new GameEvent { Id = "out-1", BallLeftFieldTouchLine = new() { ByTeam = Team.Blue } };
            if (scenario == "mismatched_touch_line_type")
                touchLine.Type = GameEvent.Types.Type.PlacementFailed;
            referee.GameEvents.Add(touchLine);
            if (scenario == "earlier_episode_with_interference")
                referee.GameEvents.Add(new GameEvent { PlacementSucceeded = new() { ByTeam = Team.Yellow } });
            if (scenario == "earlier_episode_with_too_fast_in_stop")
                referee.GameEvents.Add(new GameEvent { PlacementFailed = new() { ByTeam = Team.Yellow } });
            referee.GameEvents.Add(new GameEvent { BotInterferedPlacement = new() { ByTeam = Team.Blue } });
            if (scenario is "too_fast_in_stop_appended" or "earlier_episode_with_too_fast_in_stop")
                referee.GameEvents.Add(new GameEvent { BotTooFastInStop = new() { ByTeam = Team.Blue } });
            udp = udp with { OfficialPlacementEventId = UdpRefereeCommandSource.GetOfficialPlacementEventId(referee) };
        }
        if (scenario.StartsWith("double_touch", StringComparison.Ordinal))
        {
            var referee = new Referee { Command = udp.Command, CommandCounter = udp.CommandCounter,
                NextCommand = udp.NextCommand!.Value, DesignatedPosition = new() { X = 1000, Y = 2000 } };
            referee.GameEvents.Add(new GameEvent
            {
                Id = "double-1",
                Type = GameEvent.Types.Type.AttackerDoubleTouchedBall,
                AttackerDoubleTouchedBall = new() { ByTeam = Team.Blue, Location = new() { X = 3, Y = 4 } },
            });
            udp = udp with { OfficialPlacementEventId = UdpRefereeCommandSource.GetOfficialPlacementEventId(referee) };
        }
        if (scenario.StartsWith("goal_line_", StringComparison.Ordinal))
        {
            var isGoalKick = scenario == "goal_line_goal_kick";
            var referee = new Referee
            {
                Command = udp.Command,
                CommandCounter = udp.CommandCounter,
                DesignatedPosition = new() { X = 5800, Y = 4300 },
                NextCommand = scenario switch
                {
                    "goal_line_penalty" => Referee.Types.Command.PreparePenaltyYellow,
                    "goal_line_wrong_restart_team" => Referee.Types.Command.DirectFreeBlue,
                    _ => udp.NextCommand!.Value,
                },
            };
            referee.GameEvents.Add(scenario == "goal_line_scored_goal"
                ? new GameEvent { Id = "goal-1", Type = GameEvent.Types.Type.Goal, Goal = new() { ByTeam = Team.Blue } }
                : new GameEvent
                {
                    Id = "goal-out-1",
                    Type = scenario == "goal_line_type_mismatch" ? GameEvent.Types.Type.Goal : GameEvent.Types.Type.BallLeftFieldGoalLine,
                    BallLeftFieldGoalLine = new()
                    {
                        ByTeam = Team.Blue,
                        Location = scenario == "goal_line_missing_location" ? null : new() { X = isGoalKick ? -6.1f : 6.1f, Y = 2 },
                    },
                });
            if (scenario == "goal_line_old_episode")
                referee.GameEvents.Add(new GameEvent { PlacementFailed = new() { ByTeam = Team.Yellow } });

            // Different official GC fixtures for a corner and a goal kick, both distinct from the raw exit point.
            var officialX = isGoalKick ? -5f : 5.8f;
            udp = udp with
            {
                OfficialPlacementEventId = UdpRefereeCommandSource.GetOfficialPlacementEventId(referee),
                NextCommand = referee.NextCommand,
                DesignatedPositionX = officialX * 1000,
                DesignatedPositionY = 4300,
                SourceIdentifier = scenario == "goal_line_other_match" ? "other-gc" : udp.SourceIdentifier,
                Command = scenario == "goal_line_other_assigned_team" ? Referee.Types.Command.BallPlacementBlue : udp.Command,
            };
            var assignedTeam = scenario is "goal_line_other_assigned_team" or "goal_line_team_mismatch" ? "BLUE" : "YELLOW";
            api = api with { PlacementX = officialX, PlacementY = 4.3f, CommandForTeam = assignedTeam, PhaseForTeam = assignedTeam };
            current = current with { PlacementX = officialX, PlacementY = scenario == "goal_line_position_mismatch" ? 3 : 4.3f };
        }
        if (scenario is "keeper_held_ball" or "placement_failed_handoff")
        {
            var placementCommand = scenario == "keeper_held_ball"
                ? Referee.Types.Command.BallPlacementBlue : Referee.Types.Command.BallPlacementYellow;
            var assignedTeam = scenario == "keeper_held_ball" ? "BLUE" : "YELLOW";
            var referee = new Referee
            {
                Command = placementCommand, CommandCounter = udp.CommandCounter,
                NextCommand = Referee.Types.Command.DirectFreeBlue,
                DesignatedPosition = new() { X = 1000, Y = 2000 },
            };
            referee.GameEvents.Add(new GameEvent { KeeperHeldBall = new() { ByTeam = Team.Yellow } });
            referee.GameEvents.Add(new GameEvent { MultipleFouls = new() { ByTeam = Team.Yellow } });
            if (scenario == "placement_failed_handoff")
                referee.GameEvents.Add(new GameEvent { PlacementFailed = new() { ByTeam = Team.Blue } });
            udp = udp with { Command = placementCommand, NextCommand = referee.NextCommand,
                OfficialPlacementEventId = UdpRefereeCommandSource.GetOfficialPlacementEventId(referee) };
            api = api with { CommandForTeam = assignedTeam, PhaseForTeam = assignedTeam, NextCommandForTeam = "BLUE" };
            current = current with { NextCommandForTeam = "BLUE" };
        }
        switch (scenario)
        {
            case "no_touch_line_event": udp = udp with { OfficialPlacementEventId = null }; break;
            case "wrong_source": udp = udp with { SourceIdentifier = "other" }; break;
            case "wrong_teams": api = api with { BlueTeamName = "other" }; break;
            case "double_touch_wrong_position":
            case "wrong_position": api = api with { PlacementX = 3 }; break;
            case "stale_gc": current = current with { PlacementY = 3 }; break;
            case "post_game_with_placement": udp = udp with { Stage = Referee.Types.Stage.PostGame }; break;
            case "shootout_placement":
                udp = udp with { Stage = Referee.Types.Stage.PenaltyShootout };
                api = api with { Stage = "PENALTY_SHOOTOUT" };
                current = current with { Stage = "PENALTY_SHOOTOUT" };
                goto case "official_before_penalty";
            case "official_before_penalty":
                udp = udp with { NextCommand = Referee.Types.Command.PreparePenaltyYellow };
                current = current with { NextCommand = "PENALTY" };
                goto case "penalty_next";
            case "penalty_next": api = api with { NextCommand = "PENALTY" }; break;
        }

        var sent = new List<byte[]>();
        var logger = new RecordingLogger<WindowsOfficialOutPlacement>();
        var sendFails = scenario == "double_touch_send_failure";
        var dockerExecFails = scenario == "double_touch_docker_exec_failure";
        var sendStartedAtUtc = DateTimeOffset.Parse("2026-12-11T12:00:00.1234567+00:00");
        var sendReturnedAtUtc = DateTimeOffset.Parse("2026-12-11T12:00:00.2234567+00:00");
        var archiveEvidence = new WindowsMatchMcapArchiveEvidence();
        var sample = new RefereeLifecycleObservation(1, udp, "BallPlacement", "BallPlacement", api.Stage, null, api);
        var latest = sample with { RequestSequence = 2, Udp = udp with { PacketTimestamp = 215 } };
        var verified = false;
        var placement = new WindowsOfficialOutPlacement(initial,
            _ =>
            {
                verified = true;
                if (scenario == "resumed_during_ownership_check")
                {
                    current = current with { Command = "Direct", Phase = "Running" };
                    latest = latest with { Udp = latest.Udp with { Command = Referee.Types.Command.DirectFreeYellow } };
                }
                if (scenario == "new_episode_during_ownership_check")
                    latest = latest with { Udp = latest.Udp with { OfficialPlacementEventId = "out-2", CommandCounter = 4 } };
                if (scenario == "same_counter_target_changed")
                    latest = latest with { Udp = latest.Udp with { DesignatedPositionX = 1200 } };
                if (scenario == "same_counter_team_changed")
                    latest = latest with { Udp = latest.Udp with { Command = Referee.Types.Command.BallPlacementBlue } };
                if (scenario == "source_changed_in_recheck")
                    latest = latest with { Udp = latest.Udp with { SourceIdentifier = "other-gc" } };
                if (scenario == "stop_in_recheck")
                    latest = latest with { Udp = latest.Udp with { Command = Referee.Types.Command.Stop } };
                if (scenario == "post_game_in_recheck")
                    latest = latest with { Udp = latest.Udp with { Stage = Referee.Types.Stage.PostGame } };
                if (scenario == "half_changed_during_ownership_check")
                    latest = latest with { Udp = latest.Udp with { Stage = Referee.Types.Stage.NormalSecondHalf } };
                if (scenario == "no_new_udp_packet")
                    latest = latest with { Udp = latest.Udp with { PacketTimestamp = udp.PacketTimestamp } };
                return Task.FromResult("owned-transfer");
            },
            _ =>
            {
                Assert.True(verified);
                return Task.FromResult<GameControllerContinuationState?>(current);
            },
            (_, _) => Task.FromResult(scenario == "resumed_before_final_observation"
                ? latest with { Udp = latest.Udp with { Command = Referee.Types.Command.DirectFreeYellow } }
                : latest),
            (target, payload, _) =>
            {
                Assert.Equal("owned-transfer", target);
                sent.Add(payload);
                if (sendFails)
                    return Task.FromException<SimulatorControlSendEvidence>(
                        new SocketException((int)SocketError.MessageSize));
                if (dockerExecFails)
                    return Task.FromResult(new SimulatorControlSendEvidence(
                        "local_send_not_confirmed", null, null, null, null)
                    {
                        DockerExitCode = 23,
                        DockerStandardError = "docker exec failed token=private-value",
                    });
                return Task.FromResult(new SimulatorControlSendEvidence(
                    "local_send_completed", sendStartedAtUtc, sendReturnedAtUtc, payload.Length, null));
            }, "run-test", logger, archiveEvidence);
        if (scenario == "goal_center_disabled_without_vision")
        {
            var requests = 0;
            var unavailableVision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task ObserveGoal(RefereeLifecycleObservation _, CancellationToken __)
            {
                requests++;
                return unavailableVision.Task;
            }

            var scoredStop = sample with
            {
                RequestSequence = 0,
                Udp = sample.Udp with { Command = Referee.Types.Command.Stop, YellowScore = 1, PacketTimestamp = 205 },
            };
            var stop = WindowsDevelopmentMatch.ObserveMatchPlacementsAsync(scoredStop, placement, false,
                ObserveGoal, CancellationToken.None);
            Assert.True(stop.IsCompletedSuccessfully);
            var official = WindowsDevelopmentMatch.ObserveMatchPlacementsAsync(sample, placement, false,
                ObserveGoal, CancellationToken.None);
            await official.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(0, requests);
        }
        else if (sendFails)
            await Assert.ThrowsAsync<SocketException>(() => placement.ObserveAsync(sample, CancellationToken.None));
        else if (dockerExecFails)
            await Assert.ThrowsAsync<InvalidOperationException>(() => placement.ObserveAsync(sample, CancellationToken.None));
        else
            await placement.ObserveAsync(sample, CancellationToken.None);
        if (scenario is "stop_in_recheck" or "post_game_in_recheck" or "source_changed_in_recheck")
        {
            await placement.ObserveAsync(sample with { RequestSequence = 3 }, CancellationToken.None);
            Assert.Empty(sent);
        }
        if (scenario is "new_target_after_dispatch" or "new_team_after_dispatch")
        {
            var revised = udp with { PacketTimestamp = 220 };
            if (scenario == "new_target_after_dispatch")
            {
                revised = revised with { DesignatedPositionX = 1500 };
                api = api with { PlacementX = 1.5f };
                current = current with { PlacementX = 1.5f };
            }
            else
            {
                revised = revised with { Command = Referee.Types.Command.BallPlacementBlue, OfficialPlacementEventId = "3:BallPlacementBlue" };
                api = api with { CommandForTeam = "BLUE", PhaseForTeam = "BLUE" };
            }
            var revisedSample = sample with { RequestSequence = 3, Udp = revised, ApiSnapshot = api };
            latest = revisedSample with { RequestSequence = 4, Udp = revised with { PacketTimestamp = 225 } };
            await placement.ObserveAsync(revisedSample, CancellationToken.None);
            await placement.ObserveAsync(sample with { RequestSequence = 5 }, CancellationToken.None);
            Assert.Equal(2, sent.Count);
            Assert.Equal(scenario == "new_target_after_dispatch" ? 1.5f : 1f,
                SimulatorCommand.Parser.ParseFrom(sent[1]).Control.TeleportBall.X);
            return;
        }
        if (scenario is "same_episode_new_udp" or "goal_line_corner" or "goal_line_goal_kick")
        {
            // The second observation could send again if episode deduplication were absent.
            latest = sample with { RequestSequence = 4, Udp = udp with { PacketTimestamp = 225 } };
            await placement.ObserveAsync(sample with
            {
                RequestSequence = 3, Udp = udp with { PacketTimestamp = 220 },
            }, CancellationToken.None);
        }
        else
        {
            await placement.ObserveAsync(sample with
            {
                RequestSequence = 2, Udp = udp with { PacketTimestamp = 220, CommandCounter = 4 },
            }, CancellationToken.None);
        }

        if (!expected)
        {
            Assert.Empty(sent);
            Assert.Contains(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_OFFICIAL_PLACEMENT_SKIPPED", StringComparison.Ordinal));
            Assert.Empty(archiveEvidence.Snapshot().PlacementSends);
            return;
        }

        var command = SimulatorCommand.Parser.ParseFrom(Assert.Single(sent));
        Assert.Empty(command.Control.TeleportRobot);
        var expectedPosition = scenario switch
        {
            var name when name.StartsWith("goal_line_", StringComparison.Ordinal) && name != "goal_line_goal_kick" => (5.8f, 4.3f),
            "goal_line_goal_kick" => (-5f, 4.3f),
            _ => (1f, 2f),
        };
        Assert.Equal(
            sendFails || dockerExecFails
                ? $"WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run=run-test episode={udp.OfficialPlacementEventId} counter=3 team={api.PhaseForTeam} x_m={expectedPosition.Item1} y_m={expectedPosition.Item2} send_started_at_utc=(null) send_returned_at_utc=(null) sent_bytes=(null) docker_exit={(dockerExecFails ? "23" : "(null)")} stderr_present={dockerExecFails} result=local_send_not_confirmed evidence=none effect=unconfirmed"
                : $"WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run=run-test episode={udp.OfficialPlacementEventId} counter=3 team={api.PhaseForTeam} x_m={expectedPosition.Item1} y_m={expectedPosition.Item2} send_started_at_utc={sendStartedAtUtc:O} send_returned_at_utc={sendReturnedAtUtc:O} sent_bytes={sent[0].Length} docker_exit=(null) stderr_present=False result=local_send_completed evidence=udp_socket_send effect=unconfirmed",
            Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND", StringComparison.Ordinal)));
        if (dockerExecFails)
            Assert.DoesNotContain("private-value", Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND", StringComparison.Ordinal)));
        Assert.Equal(expectedPosition, (command.Control.TeleportBall.X, command.Control.TeleportBall.Y));
        Assert.Equal(0, command.Control.TeleportBall.Vx);
        Assert.Equal(0, command.Control.TeleportBall.Vy);
        var recorded = Assert.Single(archiveEvidence.Snapshot().PlacementSends);
        Assert.Equal(udp.OfficialPlacementEventId, recorded.Episode);
        Assert.Equal(3u, recorded.Counter);
        Assert.Equal(api.PhaseForTeam, recorded.Team);
        Assert.Equal(expectedPosition.Item1, recorded.XMetres);
        Assert.Equal(expectedPosition.Item2, recorded.YMetres);
        Assert.Equal(sendFails || dockerExecFails ? "local_send_not_confirmed" : "local_send_completed", recorded.Result);
        Assert.Equal(sendFails || dockerExecFails ? null : (DateTimeOffset?)sendReturnedAtUtc, recorded.SendCompletedAtUtc);
    }

    [Fact]
    public async Task SimulatorControlSendEvidenceBracketsTheDatagramDeliveredToTheSocket()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
        byte[] payload = [1, 2, 3, 4];

        var sendTask = SimulatorControlDatagramSender.SendAsync(payload, endpoint, timeout.Token);
        var received = await receiver.ReceiveAsync(timeout.Token);
        var evidence = await sendTask;

        Assert.Equal("local_send_completed", evidence.Result);
        Assert.Equal(payload, received.Buffer);
        Assert.Equal(payload.Length, evidence.SentBytes);
        Assert.True(evidence.SendStartedAtUtc <= evidence.SendReturnedAtUtc);
        Assert.Equal(TimeSpan.Zero, evidence.SendStartedAtUtc!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, evidence.SendReturnedAtUtc!.Value.Offset);
        Assert.Null(evidence.ErrorType);
    }

    [Fact]
    public async Task SimulatorControlDatagramSenderRethrowsSocketSendFailure()
    {
        var oversizedDatagram = new byte[65_508];

        await Assert.ThrowsAsync<SocketException>(() => SimulatorControlDatagramSender.SendAsync(
            oversizedDatagram, new IPEndPoint(IPAddress.Loopback, 10300)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    public void SuccessfulDockerExitContinuesWithoutUsableOptionalEvidence(string stdout)
    {
        var evidence = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
            new ComposeCommandResult(0, stdout, "non-authoritative diagnostic"), 4);

        Assert.Equal("local_send_completed", evidence.Result);
        Assert.Null(evidence.SendStartedAtUtc);
        Assert.Null(evidence.SendReturnedAtUtc);
        Assert.Null(evidence.SentBytes);
        Assert.Equal(0, evidence.DockerExitCode);
        Assert.Equal("non-authoritative diagnostic", evidence.DockerStandardError);
    }

    [Fact]
    public void SuccessfulDockerExitIgnoresContradictoryOrInvalidEvidence()
    {
        var utcStart = DateTimeOffset.Parse("2026-12-11T12:00:00.1234567+00:00");
        var utcReturn = DateTimeOffset.Parse("2026-12-11T12:00:00.2234567+00:00");
        var invalid = new[]
        {
            new SimulatorControlSendEvidence("local_send_failed", utcStart, utcReturn, null, "SocketException"),
            new SimulatorControlSendEvidence("local_send_completed", utcStart, utcReturn, 3, null),
            new SimulatorControlSendEvidence("local_send_completed", utcReturn, utcStart, 4, null),
            new SimulatorControlSendEvidence("local_send_completed", utcStart.ToOffset(TimeSpan.FromHours(1)), utcReturn.ToOffset(TimeSpan.FromHours(1)), 4, null),
            new SimulatorControlSendEvidence("local_send_completed", null, utcReturn, 4, null),
        };

        foreach (var item in invalid)
        {
            var stdout = JsonSerializer.Serialize(item, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var evidence = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
                new ComposeCommandResult(0, stdout, ""), 4);

            Assert.Equal("local_send_completed", evidence.Result);
            Assert.Null(evidence.SendStartedAtUtc);
            Assert.Null(evidence.SendReturnedAtUtc);
            Assert.Null(evidence.SentBytes);
        }
    }

    [Fact]
    public void SuccessfulDockerExitAcceptsEvidenceOnlyForUtcWindowAndExactPayloadSize()
    {
        var expected = new SimulatorControlSendEvidence("local_send_completed",
            DateTimeOffset.Parse("2026-12-11T12:00:00.1234567+00:00"),
            DateTimeOffset.Parse("2026-12-11T12:00:00.2234567+00:00"), 4, null)
        {
            DockerExitCode = 0,
            DockerStandardError = "",
        };
        var stdout = JsonSerializer.Serialize(expected, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var actual = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
            new ComposeCommandResult(0, stdout, ""), 4);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(23, "")]
    [InlineData(23, "{")]
    [InlineData(125, "{\"result\":\"local_send_completed\",\"sendStartedAtUtc\":\"2026-12-11T12:00:00+00:00\",\"sendReturnedAtUtc\":\"2026-12-11T12:00:01+00:00\",\"sentBytes\":4}")]
    public void FailedDockerExecPreservesActualExitAndStderrWithoutUdpEvidence(int exitCode, string stdout)
    {
        var evidence = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
            new ComposeCommandResult(exitCode, stdout, "container disappeared\n"), 4);

        Assert.Equal("local_send_not_confirmed", evidence.Result);
        Assert.Null(evidence.SendStartedAtUtc);
        Assert.Null(evidence.SendReturnedAtUtc);
        Assert.Null(evidence.SentBytes);
        Assert.Equal(exitCode, evidence.DockerExitCode);
        Assert.Equal("container disappeared\n", evidence.DockerStandardError);
        var exception = WindowsDevelopmentMatchInputs.CreateDockerFailureException(
            "exec", evidence.DockerExitCode!.Value, evidence.DockerStandardError);
        Assert.Equal($"Docker exec failed ({exitCode}): container disappeared", exception.Message);
    }

    [Fact]
    public void EvidenceOutputFailureDoesNotChangeTheCompletedSendResult()
    {
        var evidence = new SimulatorControlSendEvidence("local_send_completed",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 4, null);

        var exception = Record.Exception(() => SimulatorControlDatagramSender.WriteEvidenceBestEffort(
            new FailingTextWriter(), evidence));

        Assert.Null(exception);
        Assert.Equal("local_send_completed", evidence.Result);
    }

    [Fact]
    public async Task TrackerObservationWaitsForDuckAfterOtherSources()
    {
        var datagrams = new Queue<string>([
            TrackerDatagram("TIGERs", "tigers"),
            TrackerDatagram("TIGERs", "ibis"),
            TrackerDatagram("ibis", "other"),
            TrackerDatagram("ibis", "ibis", hasFrame: false),
            TrackerDatagram("ibis", "ibis"),
        ]);
        var udp = new ComposeMatchUdp((_, args) =>
        {
            Assert.Equal("tracker", args[^1]);
            return Task.FromResult(datagrams.Dequeue());
        });

        var sample = await WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, CancellationToken.None);
        Assert.Equal("ibis", sample.SourceName);
        Assert.Equal(42u, sample.FrameNumber);
        Assert.Empty(datagrams);
    }

    [Fact]
    public async Task TrackerObservationHonorsDeadlineAfterForeignFrame()
    {
        using var deadline = new CancellationTokenSource();
        var reads = 0;
        var udp = new ComposeMatchUdp(async (token, _) =>
        {
            Assert.Equal(deadline.Token, token);
            if (++reads == 1)
                return TrackerDatagram("TIGERs", "tigers");

            // Expire the caller's deadline while the next receive is pending.
            deadline.CancelAfter(TimeSpan.FromMilliseconds(20));
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, deadline.Token));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task TrackerObservationRejectsFrameReturnedDuringCancellation()
    {
        using var stopping = new CancellationTokenSource();
        var udp = new ComposeMatchUdp((_, _) =>
        {
            stopping.Cancel();
            return Task.FromResult(TrackerDatagram("ibis", "ibis"));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, stopping.Token));
    }

    private static string TrackerDatagram(string source, string uuid, bool hasFrame = true) =>
        Convert.ToBase64String(new TrackerWrapperPacket
        {
            SourceName = source,
            Uuid = uuid,
            TrackedFrame = hasFrame ? new TrackedFrame { FrameNumber = 42 } : null,
        }.ToByteArray());

    [Fact]
    public void VisionViewerUsesTheMatchNamespaceAndASeparateLoopbackEndpoint()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var stack = new ComposeSimulationStack("vision-viewer", Path.Combine(Path.GetTempPath(), "viewer-compose.yml"),
            "docker", WindowsDevelopmentMatchInputs.DockerContext);
        stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName, "cm4:test", isOwner: true);

        var output = Directory.CreateTempSubdirectory("duck-ibis-viewer-");
        try
        {
            VerifyVisionViewer(stack, builder, output.FullName);
        }
        finally { output.Delete(recursive: true); }
    }

    private static void VerifyVisionViewer(ComposeSimulationStack stack, IDistributedApplicationBuilder builder,
        string fixtureDirectory)
    {
        WindowsDevelopmentMatchInputs.AddVisionViewer(stack, builder, fixtureDirectory);

        var service = Assert.Single(stack.Services, item => item.ServiceName == "vision-viewer");
        Assert.Equal("ghcr.io/ibis-ssl/ssl-vision-client:develop", service.Image);
        Assert.True(service.SharesOwnerNamespace);
        var manifest = stack.RenderYaml();
        Assert.Contains("127.0.0.1::18082/tcp", manifest, StringComparison.Ordinal);
        Assert.Contains("target: \"/config.json\"\n        read_only: true", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("-visionAddress", manifest, StringComparison.Ordinal);
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "ibis-vision-viewer.json")));
        Assert.Equal(10020, config.RootElement.GetProperty("visionPort").GetInt32());
        Assert.Equal(11010, config.RootElement.GetProperty("trackedPort").GetInt32());
        Assert.Equal(11003, config.RootElement.GetProperty("refereePort").GetInt32());
        Assert.False(config.RootElement.GetProperty("autoBallPlacementEnabled").GetBoolean());
        Assert.False(config.RootElement.GetProperty("autoCenterAfterGoalEnabled").GetBoolean());
    }

    [Fact]
    public void PassiveMatchTrackersUseSeparateOutputsWithoutTakingOverRefereeing()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var stack = new ComposeSimulationStack("match-trackers", Path.Combine(Path.GetTempPath(), "tracker-compose.yml"),
            "docker", WindowsDevelopmentMatchInputs.DockerContext);
        stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName, "cm4:test", isOwner: true);
        WindowsDevelopmentMatchInputs.AddPassiveTrackers(stack, builder, AppContext.BaseDirectory);

        var tigers = Assert.Single(stack.Services, item => item.ServiceName == "tracker-tigers");
        var erForce = Assert.Single(stack.Services, item => item.ServiceName == "tracker-erforce");
        Assert.Equal("tigersmannheim/sumatra:latest", tigers.Image);
        Assert.Equal("roboticserlangen/autoref:2025.1.0", erForce.Image);
        Assert.True(tigers.SharesOwnerNamespace);
        Assert.True(erForce.SharesOwnerNamespace);
        var manifest = stack.RenderYaml();
        Assert.Contains("224.5.23.2:11011", manifest, StringComparison.Ordinal);
        Assert.Contains("11012", manifest, StringComparison.Ordinal);
        Assert.Contains("11033", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("--aiBlue", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("--aiYellow", manifest, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsMatchFixtureSelectsInitialSidesWithoutChangingSource(bool standardMatch)
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-sides-");
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        var source = Path.Combine(root, "state-store-initial.json.stream");
        var original = File.ReadAllBytes(source);
        try
        {
            var mounts = WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane",
                reverseInitialSides: standardMatch);
            var stateMount = Assert.Single(mounts, mount => mount.Target == "/tmp/state-store.json.stream");
            using var state = JsonDocument.Parse(File.ReadAllBytes(stateMount.Source));
            var teams = state.RootElement.GetProperty("state").GetProperty("teamState");
            Assert.Equal(standardMatch, teams.GetProperty("BLUE").GetProperty("onPositiveHalf").GetBoolean());
            Assert.Equal(!standardMatch, teams.GetProperty("YELLOW").GetProperty("onPositiveHalf").GetBoolean());
            Assert.Equal("Blue", teams.GetProperty("BLUE").GetProperty("name").GetString());
            Assert.Equal("crane", teams.GetProperty("YELLOW").GetProperty("name").GetString());
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        finally { output.Delete(recursive: true); }
    }

    [Fact]
    public void CustomNormalHalfDurationKeepsOvertimeAndOriginalFixture()
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-");
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        var originalPath = Path.Combine(root, "ssl-game-controller-match.yaml");
        var original = File.ReadAllBytes(originalPath);
        try
        {
            WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane", 60);
            var actual = File.ReadAllText(Path.Combine(output.FullName, "ssl-game-controller.yaml"));
            Assert.Contains("half-duration: 60s", actual);
            Assert.Contains("half-duration: 30s", actual);
            Assert.DoesNotContain("half-duration: 45s", actual);
            Assert.Equal(original, File.ReadAllBytes(originalPath));
            Assert.Throws<ArgumentOutOfRangeException>(() => WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane", 149));
        }
        finally { output.Delete(recursive: true); }
    }

    private const string SimulatorReference = "ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd";
    private const string SimulatorDefaultImageId = "sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79";
    private const string SimulatorPlatformImageId = "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImagePreflightKeepsDefaultImageIdSeparateFromSelectedPlatformImageId(bool prepareMissing)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-image-preflight-");
        try
        {
            var dockerfileDirectory = Path.Combine(temporary.FullName, "transfer");
            Directory.CreateDirectory(dockerfileDirectory);
            var transferBase = FixedMatchDocker.FixedImages.Single(image => image.Service == "transfer-base");
            await File.WriteAllTextAsync(Path.Combine(dockerfileDirectory, "Dockerfile"),
                $"FROM {transferBase.Reference}\nWORKDIR /app\n" +
                "COPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json SslProto.dll Google.Protobuf.dll ./\n" +
                "ENTRYPOINT [\"dotnet\", \"Duck.Testing.DevelopmentUdpTransfer.dll\"]\n");
            var builder = DistributedApplication.CreateBuilder([]);
            var stack = new ComposeSimulationStack("image-preflight", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName,
                "ghcr.io/ibis-ssl/orion-cm4-sim:fixed", isOwner: true);
            stack.AddService(builder, "simulator", "simulator", SimulatorReference);
            stack.AddService(builder, "game-controller", "game-controller", "robocupssl/ssl-game-controller:3.20.3");
            stack.AddService(builder, "crane", "crane", "ghcr.io/ibis-ssl/crane:fixed");
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", image: null,
                buildContext: dockerfileDirectory);
            WindowsDevelopmentMatchInputs.AddVisionViewer(stack, builder, temporary.FullName);
            WindowsDevelopmentMatchInputs.AddPassiveTrackers(stack, builder, AppContext.BaseDirectory);
            var runner = new ImageInspectionRunner(SimulatorReference, SimulatorDefaultImageId, SimulatorPlatformImageId);

            var preflight = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing);

            Assert.Equal(8, preflight.Images.Count);
            Assert.Contains(preflight.Images, image => image.Service == "tracker-tigers");
            Assert.Contains(preflight.Images, image => image.Service == "tracker-erforce");
            var viewer = Assert.Single(preflight.Images, image => image.Service == "vision-viewer");
            Assert.Equal("ghcr.io/ibis-ssl/ssl-vision-client:develop", viewer.Reference);
            Assert.Equal(2, runner.Calls.Count(call => call[^1] == viewer.Reference));

            var simulator = Assert.Single(preflight.Images, image => image.Service == "simulator");
            Assert.Equal(SimulatorDefaultImageId, simulator.DefaultImageId);
            Assert.Equal(SimulatorPlatformImageId, simulator.PlatformImageId);
            Assert.Equal("linux/amd64", simulator.Platform);
            var simulatorCalls = runner.Calls.Where(call => call[^1] == SimulatorReference).ToArray();
            Assert.Equal(prepareMissing ? 3 : 2, simulatorCalls.Length);
            Assert.Contains(simulatorCalls, call => !call.Contains("--platform", StringComparer.Ordinal));
            Assert.Contains(simulatorCalls, call => call.Contains("--platform", StringComparer.Ordinal));

            var observedRuntime = WindowsMatchRunningImageEvidence.Begin("simulator", simulator, requiresPreflightImage: true)
                .WithRuntimeImage(SimulatorDefaultImageId, SimulatorReference);
            Assert.Equal("captured", observedRuntime.VerificationStatus);
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(observedRuntime, "simulator");
            var differentImage = WindowsMatchRunningImageEvidence.Begin("simulator", simulator, requiresPreflightImage: true)
                .WithRuntimeImage($"sha256:{new string('9', 64)}", SimulatorReference);
            Assert.Equal("image_mismatch", differentImage.VerificationStatus);
            Assert.Throws<InvalidOperationException>(() =>
                WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(differentImage, "simulator"));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("crosses_original_deadline")]
    [InlineData("send_budget_consumed_by_log")]
    [InlineData("matched_before_deadline_returned_after")]
    [InlineData("matched_after_deadline")]
    [InlineData("late_confirmation")]
    [InlineData("late_cleanup")]
    [InlineData("not_sent")]
    [InlineData("late_send_start")]
    [InlineData("late_send_end")]
    [InlineData("no_response")]
    [InlineData("stale_or_other_match")]
    public async Task NormalStartConfirmationHasASeparateDeadlineOnlyAfterLocalSend(string scenario)
    {
        var time = new KickoffDeadlineTestClock();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>(entry =>
        {
            if (scenario == "send_budget_consumed_by_log" && entry.Contains("basis=first_kickoff_offer", StringComparison.Ordinal))
                time.Microseconds = 10_000_000;
        });
        var diagnostics = new WindowsMatchStartDiagnostics("run-test", logger, timeProvider: time);
        var confirmed = WindowsRunningSample(202, 2, 45, Referee.Types.Command.NormalStart);
        confirmed = confirmed with { Udp = confirmed.Udp with { CommandTimestamp = 201 } };
        var preparation = confirmed.Udp with
        {
            Command = Referee.Types.Command.PrepareKickoffBlue, CommandCounter = 1, PacketTimestamp = 200,
        };
        var reads = 0;
        var sendAttempts = 0;
        Task<RefereeCommandSnapshot?> Send(CancellationToken token)
        {
            sendAttempts++;
            token.ThrowIfCancellationRequested();
            diagnostics.RecordReferee(preparation);
            if (scenario == "not_sent")
                return Task.FromResult<RefereeCommandSnapshot?>(preparation);
            Assert.True(diagnostics.BeginAction(GameControllerContinueAction.NormalStart));
            time.Microseconds = scenario == "late_send_start" ? 10_000_000 : 7_783_000;
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendStarted, null);
            time.Microseconds = scenario == "late_send_end" ? 10_000_000 : 7_800_000;
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendFinished, null);
            if (scenario == "late_cleanup")
                time.Microseconds = 12_800_000;
            return Task.FromResult<RefereeCommandSnapshot?>(preparation);
        }
        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            reads++;
            Assert.False(token.IsCancellationRequested);
            time.Microseconds = scenario switch
            {
                "late_confirmation" => 12_800_000,
                "matched_after_deadline" => 12_800_001,
                "matched_before_deadline_returned_after" => 12_799_999,
                _ => 10_765_000,
            };
            if (scenario == "no_response" || scenario == "stale_or_other_match" && reads == 3)
            {
                // A raw NORMAL_START packet alone does not constitute a matched lifecycle observation.
                diagnostics.RecordReferee(confirmed.Udp);
                time.FireLatestDeadline();
                return Task.FromCanceled<RefereeLifecycleObservation>(token);
            }
            var sample = scenario == "stale_or_other_match"
                ? confirmed with
                {
                    RequestSequence = cursor + 1,
                    Udp = reads == 1
                        ? confirmed.Udp with { PacketTimestamp = preparation.PacketTimestamp }
                        : confirmed.Udp with { SourceIdentifier = "other-gc" },
                }
                : confirmed;
            var matchedAt = time.GetTimestamp();
            diagnostics.RecordMatchConsistentReferee(sample.Udp, sample.ApiSnapshot!, matchedAt, time.GetUtcNow());
            if (scenario == "matched_before_deadline_returned_after")
            {
                time.Microseconds = 12_800_001;
                time.FireLatestDeadline();
            }
            return Task.FromResult(sample with { MatchedAtTimestamp = matchedAt });
        }

        Task<RefereeLifecycleObservation> Verify() => WindowsDevelopmentMatch.SendAndConfirmInitialKickoffAsync(
            preparation, Send, Read, diagnostics, CancellationToken.None, time);

        if (scenario is "crosses_original_deadline" or "matched_before_deadline_returned_after")
        {
            var result = await Verify();
            Assert.Equal(confirmed.Udp, result.Udp);
            Assert.Equal(scenario == "crosses_original_deadline" ? 10_765_000L : 12_799_999L, result.MatchedAtTimestamp);
            Assert.Equal(1, reads);
            Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_SEND", StringComparison.Ordinal));
            Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_UDP", StringComparison.Ordinal));
        }
        else if (scenario is "no_response" or "stale_or_other_match")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Verify);
            Assert.Equal(scenario == "stale_or_other_match" ? 3 : 1, reads);
        }
        else
        {
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
            Assert.Equal(scenario is "late_confirmation" or "matched_after_deadline" ? 1 : 0, reads);
        }
        Assert.Equal(scenario == "send_budget_consumed_by_log" ? 0 : 1, sendAttempts);
    }

    [Theory]
    [InlineData(false, -1, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    [InlineData(false, -1, true)]
    [InlineData(true, -1, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, -1, true)]
    public async Task KickoffUsesParsedApiTimeEvenWhenSocketCloseCrossesDeadline(
        bool runningWindow, int deadlineOffset, bool cancelExternally)
    {
        const long began = 7_800_000;
        var budget = runningWindow ? 10_000_000L : 5_000_000L;
        var deadline = began + budget;
        var parsedAt = deadline + deadlineOffset;
        using var external = new CancellationTokenSource();
        var time = new KickoffDeadlineTestClock();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var diagnostics = new WindowsMatchStartDiagnostics("run-close", logger, time);
        var active = WindowsRunningSample(202, 2, 45, Referee.Types.Command.NormalStart).Udp with
        {
            CommandTimestamp = 201,
        };
        var preparation = active with
        {
            Command = Referee.Types.Command.PrepareKickoffBlue,
            CommandCounter = 1,
            PacketTimestamp = 200,
        };
        const string output = """
            {"matchState":{"stage":"NORMAL_FIRST_HALF","command":{"type":"NORMAL_START"},"gameState":{"type":"RUNNING"},
                "teamState":{"BLUE":{"name":"Blue","goals":0},"YELLOW":{"name":"Yellow","goals":0}}}}
            """;
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket(output,
            afterReceive: () => time.Microseconds = parsedAt,
            closeOutput: () =>
            {
                time.Microseconds = deadline + 100_000;
                time.FireDeadline(TimeSpan.FromMicroseconds(runningWindow ? budget - 250_000 : budget));
                if (cancelExternally)
                    external.Cancel();
                return Task.CompletedTask;
            });
        var api = new GameControllerStateClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), timeProvider: time);
        var observation = new ComposeRefereeObservation(new DiagnosticRefereeSource(active), api, "Yellow",
            diagnostics.RecordMatchConsistentReferee);

        Task<RefereeCommandSnapshot?> Send(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            diagnostics.RecordReferee(preparation);
            Assert.True(diagnostics.BeginAction(GameControllerContinueAction.NormalStart));
            time.Microseconds = 7_783_000;
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendStarted, null);
            time.Microseconds = 7_800_000;
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendFinished, null);
            return Task.FromResult<RefereeCommandSnapshot?>(preparation);
        }

        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            time.Microseconds = deadline - 100_000;
            return observation.WaitForNextAsync(cursor, token);
        }
        Task<RefereeLifecycleObservation> Verify()
        {
            if (!runningWindow)
                return WindowsDevelopmentMatch.SendAndConfirmInitialKickoffAsync(
                    preparation, Send, Read, diagnostics, external.Token, time);

            // The earlier NORMAL_START match was returned only after its own socket close.
            time.Microseconds = began + 250_000;
            var prior = WindowsRunningSample(201, 2, 45, Referee.Types.Command.NormalStart);
            prior = prior with
            {
                MatchedAtTimestamp = began,
                ApiSnapshot = prior.ApiSnapshot! with { Phase = GameControllerMatchPhase.Kickoff },
            };
            return WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
                prior.Udp, prior, Read, diagnostics, external.Token, time);
        }

        if (cancelExternally)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(Verify);
            Assert.Equal(external.Token, error.CancellationToken);
        }
        else if (deadlineOffset < 0)
        {
            Assert.Equal(parsedAt, (await Verify()).MatchedAtTimestamp);
            if (!runningWindow)
                Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_UDP", StringComparison.Ordinal));
        }
        else
        {
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
            Assert.DoesNotContain(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_UDP", StringComparison.Ordinal));
        }
        Assert.Equal(1, socket.CloseOutputCount);
        Assert.Equal(deadline + 100_000, time.Microseconds);
    }

    [Theory]
    [InlineData("ready", true)]
    [InlineData("already_started", false)]
    [InlineData("foreign_match", false)]
    public async Task NormalStartRechecksMatchStateOnTheSendingConnection(string scenario, bool expected)
    {
        var time = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10), enforceSendDeadline: true);
        var output = JsonSerializer.Serialize(new
        {
            matchState = new
            {
                stage = scenario == "already_started" ? "NORMAL_FIRST_HALF" : "NORMAL_FIRST_HALF_PRE",
                command = new { type = scenario == "already_started" ? "NORMAL_START" : "KICKOFF", forTeam = "BLUE" },
                gameState = new { type = scenario == "already_started" ? "RUNNING" : "KICKOFF", forTeam = "BLUE" },
                teamState = new
                {
                    BLUE = new { name = scenario == "foreign_match" ? "foreign" : "Blue", goals = 0 },
                    YELLOW = new { name = "Yellow", goals = 0 },
                },
            },
        });
        using var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket(
            """{"gcState":{"continueActions":[]}}""", subsequentMessages: ["""{"config":{"autoContinue":false}}""", output]);
        var wire = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(wire, diagnostics);
        var preparation = WindowsRunningSample(200, 1, 45, Referee.Types.Command.PrepareKickoffBlue).Udp with
        {
            Stage = Referee.Types.Stage.NormalFirstHalfPre,
        };
        Task Send() => control.RecordActionAsync(GameControllerContinueAction.NormalStart,
            () => wire.SendInitialNormalStartAsync(preparation, CancellationToken.None));

        if (expected)
            await Send();
        else
            await Assert.ThrowsAsync<InvalidOperationException>(Send);

        Assert.Equal(expected ? 1 : 0, socket.SendCalls);
        Assert.Equal(expected, diagnostics.StartNormalStartConfirmation(TimeSpan.FromSeconds(5)) is not null);
        Assert.Equal(expected ? "send_completed_locally" : "not_sent", Assert.Single(diagnostics.Snapshot()).LocalSendOutcome);
    }

    [Fact]
    public async Task KickoffConfirmationRequiresMatchedGameControllerAndRefereeForTheSameTeams()
    {
        var raw = Sample(200, 45).Udp with
        {
            BlueTeamName = "TIGERs", YellowTeamName = "Crane", SourceIdentifier = "gc",
        };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running,
            Stage: "NORMAL_FIRST_HALF", BlueScore: 0, YellowScore: 0, BlueTeamName: "TIGERs", YellowTeamName: "Crane");
        var frames = new Queue<RefereeLifecycleObservation>(
        [
            Sample(200, 45) with { Udp = raw, ApiSnapshot = api with { BlueTeamName = "Other" } },
            Sample(201, 45) with { Udp = raw with { PacketTimestamp = 201, SourceIdentifier = "other" }, ApiSnapshot = api },
            Sample(202, 45) with { Udp = raw with { PacketTimestamp = 202 }, ApiSnapshot = api },
        ]);
        var confirmed = await WindowsDevelopmentMatch.ConfirmInitialKickoffAsync(
            raw, raw, (_, _) => Task.FromResult(frames.Dequeue()), CancellationToken.None);
        Assert.Equal(202ul, confirmed.Udp.PacketTimestamp);
        Assert.Empty(frames);
    }

    [Theory]
    [InlineData(1_316_000, true)]
    [InlineData(9_999_999, true)]
    [InlineData(10_000_000, false)]
    public async Task RunningConfirmationKeepsItsOwnDeadline(long runningAt, bool accepted)
    {
        var time = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        var kickoff = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart);
        var confirmed = kickoff with { MatchedAtTimestamp = 0, ApiSnapshot = kickoff.ApiSnapshot! with { Phase = GameControllerMatchPhase.Kickoff } };
        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            Assert.Equal(200, cursor);
            token.ThrowIfCancellationRequested();
            time.Microseconds = runningAt;
            return Task.FromResult(WindowsRunningSample(210, 2, 45, Referee.Types.Command.NormalStart) with { MatchedAtTimestamp = runningAt });
        }
        Task<RefereeLifecycleObservation> Verify() => WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
            kickoff.Udp, confirmed, Read, diagnostics, CancellationToken.None, time);

        if (accepted)
            Assert.Equal(210ul, (await Verify()).Udp.PacketTimestamp);
        else
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
    }

    [Fact]
    public async Task ConfirmedRunningIsReusedAndAnUnverifiedStopDoesNotStartTheMatch()
    {
        var kickoff = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart) with { MatchedAtTimestamp = 0 };
        var diagnostics = new WindowsMatchStartDiagnostics();
        Assert.Same(kickoff, await WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
            kickoff.Udp, kickoff, (_, _) => throw new InvalidOperationException("Unexpected referee read."),
            diagnostics, CancellationToken.None));

        var confirmed = kickoff with { MatchedAtTimestamp = 0, ApiSnapshot = kickoff.ApiSnapshot! with { Phase = GameControllerMatchPhase.Kickoff } };
        var stop = WindowsRunningSample(210, 3, 45, Referee.Types.Command.Stop);
        await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
            kickoff.Udp, confirmed, (_, _) => Task.FromResult(stop), diagnostics, CancellationToken.None, new KickoffTestClock()));
    }

    [Theory]
    [InlineData("normal", true)]
    [InlineData("opening_out_no_success_stop", true)]
    [InlineData("no_clock_decrease", false)]
    [InlineData("mismatched_gc", false)]
    [InlineData("stale_baseline", false)]
    [InlineData("mismatched_source", false)]
    public void ContinuedClockRequiresTwoFreshMatchingRunningObservations(string scenario, bool expected)
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var kickoff = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart).Udp;
        progress.RecordInitialKickoff(kickoff);
        bool Observe(RefereeLifecycleObservation sample) =>
            WindowsDevelopmentMatch.ObserveContinuedClock(kickoff, progress, sample, diagnostics);

        if (scenario == "normal")
        {
            Assert.False(Observe(WindowsRunningSample(210, 2, 45, kickoff.Command)));
            Assert.True(Observe(WindowsRunningSample(220, 2, 44, kickoff.Command)));
            return;
        }

        Assert.False(Observe(WindowsRunningSample(210, 3, 45, Referee.Types.Command.Stop)));
        Assert.False(Observe(WindowsRunningSample(220, 4, 45, Referee.Types.Command.BallPlacementBlue)));
        var direct = Referee.Types.Command.DirectFreeBlue;
        var first = WindowsRunningSample(scenario == "stale_baseline" ? 199ul : 240ul, 6, 44, direct);
        if (scenario == "mismatched_gc")
            first = first with { ApiSnapshot = first.ApiSnapshot! with { CommandForTeam = "YELLOW" } };
        if (scenario == "mismatched_source")
            first = first with { Udp = first.Udp with { SourceIdentifier = "other" } };
        Assert.False(Observe(first));
        Assert.Equal(expected, Observe(WindowsRunningSample(250, 6, scenario == "no_clock_decrease" ? 44 : 43, direct)));
        Assert.Equal(expected, progress.Evidence is not null);
    }

    [Theory]
    [InlineData("fresh_decrease", true)]
    [InlineData("no_initial_clock", false)]
    [InlineData("no_later_clock", false)]
    [InlineData("older_packet", false)]
    [InlineData("same_packet", false)]
    [InlineData("same_clock", false)]
    [InlineData("new_command", false)]
    [InlineData("new_half", false)]
    public void VerifiedInitialRunningSeedsClockProgressBeforeImmediateOut(string scenario, bool expected)
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var running = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart);
        if (scenario == "no_initial_clock")
            running = running with { Udp = running.Udp with { StageTimeLeftMicroseconds = null } };

        progress.RecordInitialRunning(running);
        Assert.Null(progress.Evidence);

        var packet = scenario switch { "older_packet" => 199ul, "same_packet" => 200ul, _ => 210ul };
        var later = scenario == "new_command"
            ? WindowsRunningSample(packet, 3, 44, Referee.Types.Command.DirectFreeBlue)
            : WindowsRunningSample(packet, 2, scenario == "same_clock" ? 45 : 44, Referee.Types.Command.NormalStart);
        if (scenario == "no_later_clock")
            later = later with { Udp = later.Udp with { StageTimeLeftMicroseconds = null } };
        if (scenario == "new_half")
            later = later with
            {
                Udp = later.Udp with { Stage = Referee.Types.Stage.NormalSecondHalf },
                ApiStage = "NORMAL_SECOND_HALF",
                ApiSnapshot = later.ApiSnapshot! with { Stage = "NORMAL_SECOND_HALF" },
            };

        Assert.Equal(expected, WindowsDevelopmentMatch.ObserveContinuedClock(running.Udp, progress, later, diagnostics));
        var evidence = progress.Evidence;
        var stop = WindowsRunningSample(220, 4, 44, Referee.Types.Command.Stop);
        Assert.False(WindowsDevelopmentMatch.ObserveContinuedClock(running.Udp, progress, stop, diagnostics));
        Assert.Same(evidence, progress.Evidence);
        if (expected)
        {
            Assert.Equal(200ul, evidence!.First.PacketTimestamp);
            Assert.Equal(210ul, evidence.Later.PacketTimestamp);
        }
        else
        {
            Assert.Null(evidence);
        }
    }

    [Theory]
    [InlineData(0L, 1_000L, true)]
    [InlineData(-1L, 1_000L, true)]
    [InlineData(0L, null, false)]
    [InlineData(-1L, 0L, false)]
    [InlineData(null, 1_000L, false)]
    public void ExplicitZeroOrNegativeClockRequiresPositiveBaseline(long? laterClock, long? firstClock, bool expected)
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var first = WindowsRunningSample(200, 2, 1, Referee.Types.Command.NormalStart);
        var later = WindowsRunningSample(210, 2, 1, Referee.Types.Command.NormalStart);
        first = first with { Udp = first.Udp with { StageTimeLeftMicroseconds = firstClock } };
        later = later with { Udp = later.Udp with { StageTimeLeftMicroseconds = laterClock } };

        progress.RecordInitialRunning(first);
        Assert.Equal(expected, WindowsDevelopmentMatch.ObserveContinuedClock(first.Udp, progress, later, diagnostics));
        if (expected)
            Assert.Equal(TimeSpan.FromMicroseconds(laterClock!.Value), progress.Evidence!.Later.StageTimeLeft);
        else
            Assert.Null(progress.Evidence);
    }

    [Fact]
    public void OneSecondHalfUsesRefereeClockWhenTheMatchedApiClockDoesNotChange()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var kickoff = WindowsRunningSample(200, 2, 1, Referee.Types.Command.NormalStart);
        var later = WindowsRunningSample(210, 2, 1, Referee.Types.Command.NormalStart);
        later = later with { Udp = later.Udp with { StageTimeLeftMicroseconds = 835_125 } };

        progress.RecordInitialRunning(kickoff);
        Assert.True(WindowsDevelopmentMatch.ObserveContinuedClock(kickoff.Udp, progress, later, diagnostics));
        Assert.Equal(TimeSpan.FromSeconds(1), progress.Evidence!.First.StageTimeLeft);
        Assert.Equal(TimeSpan.FromMicroseconds(835_125), progress.Evidence.Later.StageTimeLeft);
    }

    internal static RefereeLifecycleObservation WindowsRunningSample(ulong packet, uint counter, int seconds,
        Referee.Types.Command command)
    {
        var (kind, phase, team) = command switch
        {
            Referee.Types.Command.Stop => (GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, (string?)null),
            Referee.Types.Command.BallPlacementBlue => (GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement, "BLUE"),
            Referee.Types.Command.DirectFreeBlue => (GameControllerCommandKind.Direct, GameControllerMatchPhase.Running, "BLUE"),
            _ => (GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running, null),
        };
        var sample = Sample(packet, seconds, phase.ToString());
        var api = new GameControllerMatchSnapshot(kind, phase, sample.ApiStage, sample.ApiStageTimeLeft,
            BlueScore: 0, YellowScore: 0, CommandForTeam: team, PhaseForTeam: team,
            BlueTeamName: "Blue", YellowTeamName: "Yellow");
        return sample with
        {
            Udp = sample.Udp with { Command = command, CommandCounter = counter, SourceIdentifier = "gc",
                BlueTeamName = "Blue", YellowTeamName = "Yellow", StageTimeLeftMicroseconds = seconds * 1_000_000L },
            ApiCommand = kind.ToString(),
            ApiSnapshot = api,
        };
    }

    [Fact]
    public void ProgressRequiresRunningAndALaterFreshRefereePacketWithALowerClock()
    {
        var progress = new RefereeMatchProgress();
        progress.Observe(Sample(100, 45, "Kickoff"));
        progress.Observe(Sample(101, 44));
        progress.Observe(Sample(101, 43)); // Same referee datagram.
        progress.Observe(Sample(102, 44)); // Same clock.
        progress.Observe(Sample(103, 43, stage: "NORMAL_SECOND_HALF"));
        Assert.Null(progress.Evidence);

        progress.Observe(Sample(104, 43));
        Assert.Equal(TimeSpan.FromSeconds(44), progress.Evidence!.First.StageTimeLeft);
        Assert.Equal(TimeSpan.FromSeconds(43), progress.Evidence.Later.StageTimeLeft);
        Assert.Equal(104ul, progress.Evidence.Later.PacketTimestamp);
    }

    [Theory]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffBlue)]
    [InlineData("YELLOW", "BLUE", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("BLUE", "YELLOW", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "UNKNOWN", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "BLOCKED", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", true, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", false, null)]
    public void FirstKickoffRejectsMissingOrMismatchedTeamAndBlockedActions(
        string nextTeam, string actionTeam, string actionState, bool hasIssues, Referee.Types.Command? udpNext)
    {
        var offer = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE", TimeSpan.FromSeconds(45),
            [new("NEXT_COMMAND", actionTeam, actionState, hasIssues)], "KICKOFF", nextTeam);
        Assert.False(WindowsDevelopmentMatch.HasFirstKickoffOffer(offer, udpNext));
    }

    [Fact]
    public void TransportUsesFreshDetectionAndTrackerDeltasRatherThanHostReadiness()
    {
        var initial = Health(3, 2);
        Assert.True(WindowsDevelopmentMatch.IsFreshTransport(initial, null));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(3, 4), initial));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 2), initial));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 4, ageSeconds: 6), initial));
        Assert.True(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 4), initial));
    }

    [Theory]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", true)]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: false\n", false)]
    [InlineData("ball_info:\n  tracker_detected: false\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", false)]
    public void CraneProbeRequiresBothTrackerFlags(string output, bool expected) =>
        Assert.Equal(expected, WindowsDevelopmentMatch.HasCraneTracker(output));

    [Theory]
    [InlineData("index", "expected", "linux", "amd64", "captured")]
    [InlineData("manifest", "expected", "linux", "amd64", "captured")]
    [InlineData("index", "other", "linux", "amd64", "image_mismatch")]
    [InlineData("manifest", "other", "linux", "amd64", "image_mismatch")]
    [InlineData("index", "expected", "linux", "arm64", "image_mismatch")]
    [InlineData("index", "expected", "windows", "amd64", "image_mismatch")]
    [InlineData("index", null, null, null, "image_mismatch")]
    [InlineData("index", "expected", null, null, "image_mismatch")]
    [InlineData("other", "expected", "linux", "amd64", "image_mismatch")]
    [InlineData(null, "expected", "linux", "amd64", "runtime_image_missing")]
    [InlineData("index", "expected", "linux", "amd64", "image_mismatch", false)]
    public void StandardMatchVerifiesContainerImageIdAndSelectedManifest(
        string? imageKind, string? manifestKind, string? os, string? architecture, string status, bool hasPreflightManifest = true)
    {
        // Observed in the FA780 fresh-clone run for the Simulator image.
        const string indexId = "sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79";
        const string platformId = "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554";
        var otherDigest = "sha256:" + new string('1', 64);
        var expected = new WindowsMatchImage("simulator", SimulatorReference, indexId, "linux/amd64",
            [$"simulator@{indexId}"], hasPreflightManifest ? platformId : null, platformId);
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true);
        var imageId = imageKind switch { "index" => indexId, "manifest" => platformId, "other" => otherDigest, _ => null };
        var manifestDigest = manifestKind switch { "expected" => platformId, "other" => otherDigest, _ => null };
        using var inspection = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            ImageManifestDescriptor = manifestDigest is null ? null : new { digest = manifestDigest, platform = new { os, architecture } },
        }));

        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, true,
            () => (imageId, expected.Reference), requirePlatformManifest: true, containerInspection: inspection.RootElement);

        Assert.Equal(status, result.VerificationStatus);
        Assert.Equal(manifestDigest, result.RuntimeManifestDigest);
        Assert.Equal(os is not null && architecture is not null ? $"{os}/{architecture}" : null, result.RuntimePlatform);
    }

    [Fact]
    public void RunningImageEvidencePreservesSuccessAndMismatchValuesInJsonAndLogs()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();

        var verified = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('a', 64))
            .WithRuntimeImage("sha256:preflight", "registry/simulator:unexpected-tag") with
            {
                VerificationStatus = "verified",
            };
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, verified, logger);
        WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(verified, "simulator");
        var mismatch = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('b', 64))
            .WithRuntimeImage("sha256:runtime", "registry/simulator:fixed");
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, mismatch, logger);
        Assert.Contains("differs from preflight", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(mismatch, "simulator")).Message, StringComparison.Ordinal);

        var serialized = JsonSerializer.Serialize(new { runningImages = evidence }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(serialized);
        var entries = document.RootElement.GetProperty("runningImages").EnumerateArray().ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("verified", entries[0].GetProperty("verificationStatus").GetString());
        Assert.Equal("registry/simulator:fixed", entries[0].GetProperty("preflightReference").GetString());
        Assert.Equal("sha256:preflight", entries[0].GetProperty("preflightImageId").GetString());
        Assert.Equal("sha256:platform-image", entries[0].GetProperty("platformImageId").GetString());
        Assert.Equal("registry/simulator:unexpected-tag", entries[0].GetProperty("runtimeConfigImage").GetString());
        Assert.Equal("linux/amd64", entries[0].GetProperty("selectedPlatform").GetString());
        Assert.Equal(new string('a', 64), entries[0].GetProperty("containerId").GetString());
        Assert.Equal("image_mismatch", entries[1].GetProperty("verificationStatus").GetString());
        Assert.Equal("sha256:runtime", entries[1].GetProperty("runtimeImage").GetString());
        Assert.Equal("registry/simulator:fixed", entries[1].GetProperty("runtimeConfigImage").GetString());
        Assert.Equal(new string('b', 64), entries[1].GetProperty("containerId").GetString());
        Assert.Contains(logger.Entries, entry => entry.Contains("sha256:runtime", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Contains("registry/simulator:fixed", StringComparison.Ordinal));
    }

    [Fact]
    public void PartialRunningImageFailureRetainsPreflightAndContainerEvidenceInJsonAndLogs()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var partial = WindowsMatchRunningImageEvidence.Begin("simulator", expected)
            .WithContainerId(new string('c', 64))
            .WithFailure("failed", "Docker inspect failed before returning container image data.");
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, partial, logger);
        Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(partial, "simulator"));

        var serialized = JsonSerializer.Serialize(new { runningImages = evidence }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(serialized);
        var saved = Assert.Single(document.RootElement.GetProperty("runningImages").EnumerateArray().ToArray());
        Assert.Equal("failed", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal("sha256:preflight", saved.GetProperty("preflightImageId").GetString());
        Assert.Equal("linux/amd64", saved.GetProperty("selectedPlatform").GetString());
        Assert.Equal(new string('c', 64), saved.GetProperty("containerId").GetString());
        Assert.False(saved.TryGetProperty("runtimeImage", out _));
        Assert.False(saved.TryGetProperty("runtimeConfigImage", out _));
        Assert.Contains(logger.Entries, entry => entry.Contains("Docker inspect failed", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Contains("sha256:preflight", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingRuntimeImageForLocalTransferIsARecordedFailure()
    {
        var evidence = WindowsMatchRunningImageEvidence.Begin("development-udp-transfer", null)
            .WithContainerId(new string('d', 64));
        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, true,
            () => (null, "duck-development-udp-transfer:local"));
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, result, logger);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var saved = Assert.Single(document.RootElement.EnumerateArray().ToArray());

        Assert.Equal("runtime_image_missing", result.VerificationStatus);
        Assert.Equal("Runtime Image is missing from container inspect.", result.Failure);
        Assert.Contains("image is missing", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(result, "development-udp-transfer")).Message,
            StringComparison.Ordinal);
        Assert.Null(result.RuntimeImage);
        Assert.Equal("duck-development-udp-transfer:local", result.RuntimeConfigImage);
        Assert.Equal("runtime_image_missing", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal(new string('d', 64), saved.GetProperty("containerId").GetString());
        Assert.Contains(logger.Entries, entry => entry.Contains("runtime_image_missing", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingPreflightImageIdForFixedServiceIsRejectedBeforeContainerVerification()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithFailure("preflight_image_id_missing", "The fixed image preflight ID is missing for simulator.");
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, evidence, logger);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var saved = Assert.Single(document.RootElement.EnumerateArray().ToArray());

        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true, expected));
        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true, null));
        Assert.True(WindowsDevelopmentMatch.HasRequiredPreflightImage(false, null));
        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true,
            new WindowsMatchImage("simulator", expected.Reference, "sha256:present", "linux/amd64",
                expected.RepoDigests, expected.PlatformDigest, "")));
        Assert.Contains("preflight image ID", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(evidence, "simulator")).Message,
            StringComparison.Ordinal);
        Assert.Equal("preflight_image_id_missing", evidence.VerificationStatus);
        Assert.Null(evidence.RuntimeImage);
        Assert.Equal("preflight_image_id_missing", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal("registry/simulator:fixed", saved.GetProperty("preflightReference").GetString());
        Assert.False(saved.TryGetProperty("runtimeImage", out _));
        Assert.Contains(logger.Entries, entry => entry.Contains("registry/simulator:fixed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnosticLoggerFailureDoesNotPreventResultSaveOrApplicationStop()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-windows-match-result-");
        try
        {
            var resultPath = Path.Combine(temporary.FullName, "windows-match-result.json");
            var logger = new ThrowingLogger<WindowsDevelopmentMatch>();
            var markedFailed = false;
            var stopped = false;

            var outcome = await WindowsDevelopmentMatch.PersistResultAndStopAsync(
                resultPath,
                "passed",
                () => JsonSerializer.Serialize(new { status = "passed", runId = "run-128" }),
                new { actions = Array.Empty<object>() },
                Array.Empty<object>(),
                logger,
                () => markedFailed = true,
                () => stopped = true);

            Assert.Equal("passed", outcome);
            Assert.True(File.Exists(resultPath));
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal("passed", result.RootElement.GetProperty("status").GetString());
            Assert.Equal("run-128", result.RootElement.GetProperty("runId").GetString());
            Assert.False(markedFailed);
            Assert.True(stopped);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    [Fact]
    public void OwnershipMismatchTakesPrecedenceAndDoesNotReadOrStoreForeignImageFields()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('e', 64));
        var readRuntimeFields = false;
        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, false, () =>
        {
            readRuntimeFields = true;
            return ("sha256:foreign-image", "foreign/simulator:tag");
        });
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, result, logger);

        Assert.False(readRuntimeFields);
        Assert.Equal("ownership_mismatch", result.VerificationStatus);
        Assert.Equal("Container ownership does not match the current run.", result.Failure);
        Assert.Contains("ownership", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(result, "simulator")).Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.RuntimeImage);
        Assert.Null(result.RuntimeConfigImage);
        Assert.Equal("registry/simulator:fixed", result.PreflightReference);
        Assert.Equal("sha256:preflight", result.PreflightImageId);
        Assert.Equal("linux/amd64", result.SelectedPlatform);
        Assert.Equal(new string('e', 64), result.ContainerId);
        var serialized = JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("foreign-image", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign/simulator", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign-image", Assert.Single(logger.Entries), StringComparison.Ordinal);
        Assert.DoesNotContain("foreign/simulator", Assert.Single(logger.Entries), StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsMatchDiagnosticUsesTheExistingOwnedWindowsSession()
    {
        var match = Launcher.Options.Parse(["--windows-match-diagnostic"]);
        Assert.True(match.HostRuntime);
        Assert.True(match.WindowsMatchDiagnostic);
        Assert.False(match.DockerMatch);
        Assert.False(Launcher.Options.Parse([]).PlayMatch);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--helper-free-compose"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--persistent"]));
    }

    [Fact]
    public void PlayDockerMatchSelectsStandardTigersAndAutoRefMode()
    {
        var match = Launcher.Options.Parse(["--play-docker-match"]);
        Assert.False(match.PlayMatch);
        Assert.True(match.DockerMatch);
        Assert.False(match.HostRuntime);
        Assert.False(match.WindowsMatchDiagnostic);
        Assert.Contains("--Testing:Mode=match", FixedMatchDocker.ResolveStandardImageSettings(
            _ => null, standardMatch: match.DockerMatch).CreateAppHostArguments(match.DockerMatch));
        Assert.Contains(FixedMatchDocker.StandardMatchImages, image => image.Service == "tigers-blue");
        Assert.Contains(FixedMatchDocker.StandardMatchImages, image => image.Service == "autoref-tigers");
    }

    [Fact]
    public async Task RefereeObserverParsesTheOwnedNamespaceUdpPacket()
    {
        var referee = new Referee
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 9,
            PacketTimestamp = 123,
            StageTimeLeft = 456789,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            Yellow = new() { Name = "crane" },
        };
        var receiver = new ComposeMatchUdp((_, arguments) =>
        {
            Assert.Equal(new[]
            {
                "exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                "--observe", "referee",
            }, arguments);
            return Task.FromResult(Convert.ToBase64String(referee.ToByteArray()));
        });
        using var source = new UdpRefereeCommandSource(receiver);
        var sample = await source.WaitForChangeAsync(8, CancellationToken.None);
        Assert.Equal(9u, sample.CommandCounter);
        Assert.Equal(123ul, sample.PacketTimestamp);
        Assert.Equal(456789, sample.StageTimeLeftMicroseconds);
        Assert.Equal("crane", sample.YellowTeamName);
    }

    [Fact]
    public async Task RefereeObserverDistinguishesMissingStageTimeFromExplicitZero()
    {
        static async Task<long?> ObserveStageTimeAsync(Referee packet)
        {
            var source = new UdpRefereeCommandSource(new ComposeMatchUdp((_, _) =>
                Task.FromResult(Convert.ToBase64String(packet.ToByteArray()))));
            return (await source.WaitForChangeAsync(null, CancellationToken.None)).StageTimeLeftMicroseconds;
        }

        var omitted = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1 };
        var explicitZero = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1, StageTimeLeft = 0 };

        Assert.False(omitted.HasStageTimeLeft);
        Assert.True(explicitZero.HasStageTimeLeft);
        Assert.Null(await ObserveStageTimeAsync(omitted));
        Assert.Equal(0L, await ObserveStageTimeAsync(explicitZero));
    }

    [Fact]
    public async Task StartDiagnosticsSeparatesLocalContinueSendFromControllerAndRefereeEvidence()
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        var controllerState = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE",
            TimeSpan.FromMinutes(5), [new("NORMAL_START", "YELLOW", "READY_AUTO", false)],
            "KICKOFF", "YELLOW");
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}");
        var control = new RecordingGameControllerControlClient(new DiagnosticControlClient(controllerState,
            new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
                (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone)), diagnostics);
        var refereeSnapshot = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 12, "crane",
            Referee.Types.Stage.NormalFirstHalfPre, 3456, 0, 0, Referee.Types.Command.NormalStart,
            StageTimeLeftMicroseconds: 300_000_000, CommandTimestamp: 3400, BlueTeamName: "blue", SourceIdentifier: "gc");
        var activeSnapshot = refereeSnapshot with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 13,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 4567,
            CommandTimestamp = 4500,
            StageTimeLeftMicroseconds = 299_000_000,
        };
        var referee = new Duck.Testing.AppHost.RecordingRefereeCommandSource(
            new DiagnosticRefereeSource(refereeSnapshot, activeSnapshot), diagnostics);

        Assert.Equal(refereeSnapshot, await referee.WaitForChangeAsync(null, CancellationToken.None));
        Assert.Equal(controllerState, await control.ReadContinuationStateAsync(CancellationToken.None));
        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        clock.Microseconds = 1100;
        Assert.Equal(activeSnapshot, await referee.WaitForChangeAsync(12, CancellationToken.None));
        diagnostics.RecordMatchConsistentReferee(activeSnapshot,
            new(GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running,
                BlueTeamName: "blue", YellowTeamName: "crane"));
        await control.ReadContinuationStateAsync(CancellationToken.None);

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("NormalStart", action.Action);
        Assert.Equal("send_completed_locally", action.LocalSendOutcome);
        Assert.Equal("NORMAL_START", action.CommandName);
        Assert.Equal("initial_output_received", action.GcResponse);
        Assert.Equal(activeSnapshot, action.MatchConsistentReferee!.Snapshot);
        Assert.Contains("NORMAL_START", System.Text.Encoding.UTF8.GetString(socket.SentBytes));
        Assert.Equal("acknowledgement_not_provided_by_control_send", action.Acknowledgement);
        Assert.Equal("READY_AUTO", action.LatestControllerStateBeforeSend!.State!.ContinueActions[0].State);
        Assert.Equal(12u, action.LatestRefereeBeforeSend!.Snapshot.CommandCounter);
        Assert.Equal(300_000_000, action.LatestRefereeBeforeSend.Snapshot.StageTimeLeftMicroseconds);
        Assert.Equal(13u, action.LatestRefereeAfterSend!.Snapshot.CommandCounter);
        Assert.Equal(4567ul, action.LatestRefereeAfterSend.Snapshot.PacketTimestamp);
        Assert.Equal(299_000_000, action.LatestRefereeAfterSend.Snapshot.StageTimeLeftMicroseconds);
        Assert.Equal("NORMAL_FIRST_HALF_PRE", action.LatestControllerStateAfterSend!.State!.Stage);
        Assert.NotNull(action.SendCompletedAtUtc);
        Assert.True(action.SendCompletedAtUtc >= action.SendStartedAtUtc);
        diagnostics.Finish("start_timeout");
        Assert.Equal("match_consistent_packet_observed", diagnostics.Summary!.Udp);
        Assert.Collection(logger.Entries,
            line => Assert.Contains("WINDOWS_MATCH_KICKOFF_SEND run=run-239 attempt=1 command=NORMAL_START", line),
            line => Assert.Contains("observed_counter=13", line),
            line => Assert.Contains("send=send_completed_locally gc=initial_output_received udp=match_consistent_packet_observed effect=unconfirmed", line));
    }

    [Theory]
    [InlineData("not_sent", "initial_output_cancelled")]
    [InlineData("send_failed_outcome_unknown", "initial_output_received")]
    [InlineData("send_completed_locally", "initial_output_received")]
    public async Task StartDiagnosticsDistinguishesUnsentFailedAndUnobserved(string expectedSend, string expectedGc)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}",
            failSend: expectedSend == "send_failed_outcome_unknown");
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => expectedSend == "not_sent"
                ? Task.FromException<WebSocket>(new OperationCanceledException())
                : Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);
        var before = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 12, "crane",
            Referee.Types.Stage.NormalFirstHalfPre, 3456);
        diagnostics.RecordReferee(before);
        var error = await Record.ExceptionAsync(() =>
            control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None));
        var active = before with { Command = Referee.Types.Command.NormalStart, CommandCounter = 13,
            Stage = Referee.Types.Stage.NormalFirstHalf, PacketTimestamp = 4567 };
        diagnostics.RecordReferee(active with { YellowTeamName = "different" });
        diagnostics.RecordReferee(active with { PacketTimestamp = 3456 });
        diagnostics.Finish("start_timeout");
        diagnostics.RecordReferee(active);

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal(expectedSend, action.LocalSendOutcome);
        Assert.Equal(expectedGc, action.GcResponse);
        Assert.Equal("unverified_packet_observed", diagnostics.Summary!.Udp);
        Assert.Null(action.MatchConsistentReferee);
        Assert.Collection(logger.Entries,
            line => Assert.Contains($"status={expectedSend} gc={expectedGc}", line),
            line => Assert.Contains($"send={expectedSend} gc={expectedGc} udp=unverified_packet_observed", line));
        if (expectedSend == "send_completed_locally")
        {
            Assert.Null(error);
            Assert.NotNull(action.SendCompletedAtUtc);
        }
        else
        {
            Assert.NotNull(error);
            Assert.Null(action.SendCompletedAtUtc);
            Assert.Empty(socket.SentBytes);
        }
    }

    [Theory]
    [InlineData("correlated")]
    [InlineData("foreign_pair")]
    [InlineData("wall_step")]
    [InlineData("api_blue_missing")]
    [InlineData("api_yellow_missing")]
    [InlineData("replay")]
    [InlineData("blue")]
    [InlineData("source")]
    [InlineData("source_missing")]
    [InlineData("issuance_missing")]
    public async Task KickoffSeparatesMatchConsistentUdpFromUnverifiedPackets(string kind)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}");
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);
        var baseline = new Referee
        {
            Command = Referee.Types.Command.PrepareKickoffYellow, CommandCounter = 12,
            Stage = Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp = 100,
            CommandTimestamp = 90, SourceIdentifier = "gc", Blue = new() { Name = "blue" },
            Yellow = new() { Name = "crane" },
        };
        if (kind == "foreign_pair")
        {
            baseline.Blue.Name = "Other Blue";
            baseline.SourceIdentifier = "foreign-gc";
        }
        if (kind == "wall_step") baseline.PacketTimestamp = 1100;
        var active = baseline.Clone();
        active.Command = Referee.Types.Command.NormalStart;
        active.CommandCounter++;
        active.Stage = Referee.Types.Stage.NormalFirstHalf;
        active.PacketTimestamp = kind == "wall_step" ? 1450UL : 280UL;
        active.CommandTimestamp = kind == "wall_step" ? 1270UL : kind == "replay" ? 95UL : 250UL;
        if (kind == "blue") active.Blue.Name = "other";
        if (kind == "source") active.SourceIdentifier = "other";
        if (kind == "source_missing") active.ClearSourceIdentifier();
        if (kind == "issuance_missing") active.ClearCommandTimestamp();
        var packets = new Queue<Referee>([baseline, active]);
        var receiver = new ComposeMatchUdp((_, _) =>
            Task.FromResult(Convert.ToBase64String(packets.Dequeue().ToByteArray())));
        using var udp = new UdpRefereeCommandSource(receiver);
        var source = new Duck.Testing.AppHost.RecordingRefereeCommandSource(udp, diagnostics);
        var output = JsonSerializer.Serialize(new
        {
            matchState = new
            {
                stage = "NORMAL_FIRST_HALF",
                command = new { type = "NORMAL_START", forTeam = "UNKNOWN" },
                gameState = new { type = "RUNNING" },
                teamState = new
                {
                    BLUE = new { name = kind == "api_blue_missing" ? null : "blue", goals = 0 },
                    YELLOW = new { name = kind == "api_yellow_missing" ? null : "crane", goals = 0 },
                },
            },
        });
        var api = new GameControllerStateClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(new RefereeDriverNetworkAdapterTests.RecordingWebSocket(output)), timeProvider: clock);
        var observation = new ComposeRefereeObservation(source, api, "crane", diagnostics.RecordMatchConsistentReferee);

        var preparation = await source.WaitForChangeAsync(null, CancellationToken.None);
        Assert.Equal(baseline.Blue.Name, preparation.BlueTeamName);
        Assert.Equal(baseline.SourceIdentifier, preparation.SourceIdentifier);
        Assert.Equal(90ul, preparation.CommandTimestamp);
        clock.Microseconds = kind == "wall_step" ? 100 : 30;
        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        clock.Microseconds = kind == "wall_step" ? 300 : 180;
        var matched = await observation.WaitForNextAsync(0, CancellationToken.None);
        Assert.Equal(clock.GetTimestamp(), matched.MatchedAtTimestamp);
        diagnostics.Finish("start_timeout");

        var matchConsistent = kind is "correlated" or "wall_step";
        Assert.Equal(matchConsistent, logger.Entries.Any(line =>
            line.Contains("status=match_consistent_packet_observed", StringComparison.Ordinal)));
        Assert.Contains(logger.Entries, line => line.Contains(matchConsistent
            ? "udp=match_consistent_packet_observed effect=unconfirmed"
            : "udp=unverified_packet_observed effect=unconfirmed", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, line => line.Contains("applied", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(9_999_999, 42, 31, true, "within_deadline")]
    [InlineData(10_000_000, 42, null, true, "after_deadline")]
    [InlineData(9_999_999, null, 31, false, "within_deadline")]
    public void KickoffClockSummaryShowsApiReadingAndDecisionWindow(
        long decidedAt, int? apiSeconds, int? udpSeconds, bool verified, string expectedWindow)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10));
        clock.Microseconds = decidedAt;
        diagnostics.RecordClockSample(new(2, new(Referee.Types.Command.NormalStart, 13,
                StageTimeLeftMicroseconds: udpSeconds * 1_000_000L), "NormalStart",
            "Running", "NORMAL_FIRST_HALF", apiSeconds is { } api ? TimeSpan.FromSeconds(api) : null), verified);
        clock.Microseconds = 10_100_000;

        diagnostics.Finish(verified ? "clock_verified" : "start_timeout");

        Assert.Equal(verified, diagnostics.Summary!.ClockVerified);
        Assert.Equal(verified ? DateTimeOffset.UnixEpoch.AddTicks(decidedAt * 10) : null,
            diagnostics.Summary.ClockVerifiedAtUtc);
        var summary = Assert.Single(logger.Entries);
        Assert.Contains($"clock_window={expectedWindow}", summary);
        Assert.Contains($"api_clock_us={ClockText(apiSeconds)}", summary);
        Assert.Contains($"udp_clock_us={ClockText(udpSeconds)}", summary);

        static string ClockText(int? seconds) => seconds is { } value ? (value * 1_000_000L).ToString() : "(null)";
    }

    [Theory]
    [InlineData("send_completed_locally", false, false)]
    [InlineData("send_failed_outcome_unknown", true, false)]
    [InlineData("not_sent", false, true)]
    public async Task KickoffReportsDefiniteSendOutcomeBeforeBlockedClose(
        string expectedOutcome, bool failSend, bool cancelBeforeWrite)
    {
        using var cancellation = new CancellationTokenSource();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}", failSend,
            afterReceive: cancelBeforeWrite ? cancellation.Cancel : null, closeOutput: () => releaseClose.Task);
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10));
        clock.Microseconds = 9_900_000;

        var send = control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, cancellation.Token);
        Assert.False(send.IsCompleted);
        Assert.Equal(1, socket.CloseOutputCount);
        var beforeClose = logger.Entries.ToArray();
        clock.Microseconds = 10_100_000;
        releaseClose.SetResult();
        var error = await Record.ExceptionAsync(() => send);
        if (failSend)
            Assert.IsType<WebSocketException>(error);
        else if (cancelBeforeWrite)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.Null(error);

        diagnostics.Finish("start_timeout");
        Assert.Equal(expectedOutcome, diagnostics.Summary!.NormalStartSend);
        Assert.Equal(TimeSpan.FromMilliseconds(9900), Assert.Single(diagnostics.Snapshot()).SendResultElapsed);
        Assert.Empty(diagnostics.LateSnapshot());
        Assert.Equal(cancelBeforeWrite ? 0 : 1, socket.SendCalls);
        var result = Assert.Single(beforeClose);
        Assert.Contains("WINDOWS_MATCH_KICKOFF_SEND ", result);
        Assert.Contains($"status={expectedOutcome}", result);
        Assert.Single(logger.Entries, line => line.Contains("WINDOWS_MATCH_KICKOFF_SEND ", StringComparison.Ordinal));
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KickoffExcludesTransportMilestonesAfterDeadline(bool lateInitialOutput)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10));
        void Expire() => clock.Microseconds = 10_000_000;
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}",
            afterReceive: lateInitialOutput ? Expire : null, beforeSend: lateInitialOutput ? null : Expire);
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);

        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        diagnostics.Finish("start_timeout");

        Assert.Contains(logger.Entries, line => line.Contains("WINDOWS_MATCH_KICKOFF_SUMMARY", StringComparison.Ordinal) &&
            line.Contains(lateInitialOutput ? "send=not_sent gc=initial_output_timeout" :
                "send=send_in_progress gc=initial_output_received", StringComparison.Ordinal));
        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Null(action.SendCompletedAtUtc);
        Assert.Equal(lateInitialOutput, action.InitialGcOutputAtUtc is null);
        var late = Assert.Single(diagnostics.LateSnapshot());
        Assert.Equal(action.Attempt, late.Attempt);
        Assert.NotNull(late.InitialGcOutputAtUtc);
        Assert.NotNull(late.SendCompletedAtUtc);
        Assert.Contains(logger.Entries, line => line.Contains("WINDOWS_MATCH_KICKOFF_LATE_SEND", StringComparison.Ordinal) &&
            line.Contains("status=send_completed_locally", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KickoffCancellationAfterInitialOutputDoesNotCallSocketSend()
    {
        using var cancelled = new CancellationTokenSource();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}", afterReceive: cancelled.Cancel);
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, cancelled.Token));
        diagnostics.Finish("cancelled");

        Assert.Equal(0, socket.SendCalls);
        Assert.Contains(logger.Entries, line => line.Contains("send=not_sent gc=initial_output_received", StringComparison.Ordinal));
    }

    [Fact]
    public void StartDiagnosticsSummarizesTimeoutBeforeAnyCommand()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        diagnostics.Finish("start_timeout");
        Assert.Equal("not_sent", diagnostics.Summary!.NormalStartSend);
        Assert.Equal("not_requested", diagnostics.Summary.GcResponse);
        Assert.Equal("not_observed", diagnostics.Summary.Udp);
        Assert.Empty(diagnostics.Snapshot());
    }

    [Fact]
    public void SetupAndPostSetupVisionEvidenceUsesFreshRuntimeDecodeWithoutClaimingRemoteReceipt()
    {
        var datagram = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(false);
        var setup = WindowsDevelopmentMatch.CreateSimulatorSetupEvidence("run-128", new(
            Referee.Types.Command.Stop, 10, "crane", Referee.Types.Stage.NormalFirstHalfPre,
            456, 0, 0, Referee.Types.Command.PrepareKickoffYellow, StageTimeLeftMicroseconds: 300_000_000),
            datagram, DateTimeOffset.Parse("2026-11-26T00:00:00Z"), DateTimeOffset.Parse("2026-11-26T00:00:01Z"),
            "send_completed_locally", null);
        Assert.Equal(datagram.Length, setup.DatagramLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(datagram)).ToLowerInvariant(), setup.DatagramSha256);
        Assert.Equal("acknowledgement_not_provided_by_udp_send", setup.Acknowledgement);
        Assert.DoesNotContain(Convert.ToBase64String(datagram), JsonSerializer.Serialize(setup), StringComparison.Ordinal);

        var previous = Health(3, 2);
        var receivedAt = DateTimeOffset.Parse("2026-11-26T00:00:02Z");
        var setupCompletedAt = DateTimeOffset.Parse("2026-11-26T00:00:01Z");
        var current = Health(4, 3) with
        {
            Diagnostics = Health(4, 3).Diagnostics with { LastReceivedAt = receivedAt },
        };
        Assert.True(WindowsDevelopmentMatch.IsFreshVisionDecode(current, previous));
        var vision = WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.Parse("2026-11-26T00:00:01Z"), current, previous, setupCompletedAt);
        Assert.Equal("vision_decode_observed", vision.Outcome);
        Assert.Equal("received_after_setup_send_completed", vision.SetupTimingStatus);
        Assert.Equal(setupCompletedAt, vision.SimulatorSetupSendCompletedAtUtc);
        Assert.Equal(3, vision.BaselineDecodedCount);
        Assert.Equal(4, vision.ObservedDecodedCount);
        Assert.Equal(receivedAt, vision.LastReceivedAtUtc);
        Assert.Equal("127.0.0.1:12345", vision.RemoteEndpoint);
        Assert.False(WindowsDevelopmentMatch.IsFreshVisionDecode(previous, previous));
        var earlierReceive = current with
        {
            Diagnostics = current.Diagnostics with { LastReceivedAt = setupCompletedAt.AddTicks(-1) },
        };
        Assert.Equal("received_before_or_at_setup_send_completed", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, earlierReceive, previous, setupCompletedAt).SetupTimingStatus);
        Assert.Equal("unconfirmed_timing", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, current, previous, null).SetupTimingStatus);
        var noReceiveTime = current with { Diagnostics = current.Diagnostics with { LastReceivedAt = null } };
        Assert.Equal("unconfirmed_timing", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, noReceiveTime, previous, setupCompletedAt).SetupTimingStatus);
        var timeout = WindowsDevelopmentMatch.CreatePostSetupVisionFailure(DateTimeOffset.UtcNow, previous,
            setupCompletedAt, "observation_timeout_or_canceled", "OperationCanceledException");
        Assert.Equal("observation_timeout_or_canceled", timeout.Outcome);
        Assert.Equal(3, timeout.BaselineDecodedCount);
        Assert.Null(timeout.ObservedDecodedCount);
        Assert.Equal("OperationCanceledException", timeout.ErrorType);
    }

    [Theory]
    [InlineData("unchanged", "A", 2)]
    [InlineData("before-first-half", "A", 0)]
    [InlineData("before-second-half", "A", 1)]
    [InlineData("before-first-half", null, 2)] // Diagnostic uses its existing unguarded Compose path.
    public async Task MatchPlacementUsesTheVerifiedEngineInBothHalves(string change, string? expectedEngine, int expectedSends)
    {
        var stack = new ComposeSimulationStack("duck-match", "fixture.yml", "fake-docker", "desktop-linux",
            windowsMatchEngineId: expectedEngine);
        var runner = new PlacementComposeRunner();
        var udp = WindowsDevelopmentMatch.CreateMatchUdp(stack, runner);
        var firstHalfPacket = udp.CreateKickoffSetupCommand(false);
        var setup = SimulatorCommand.Parser.ParseFrom(firstHalfPacket).Control;
        Assert.Equal(expectedEngine is null ? 22 : 0, setup.TeleportRobot.Count);
        Assert.Equal(0f, setup.TeleportBall.X);
        Assert.Equal(0f, setup.TeleportBall.Y);
        Assert.Equal(0f, setup.TeleportBall.Z);
        Assert.Equal(0f, setup.TeleportBall.Vx);
        Assert.Equal(0f, setup.TeleportBall.Vy);
        Assert.Equal(0f, setup.TeleportBall.Vz);
        var secondHalf = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "crane",
            Referee.Types.Stage.NormalSecondHalfPre, 3456, 0, 0, Referee.Types.Command.PrepareKickoffBlue)
        {
            BlueTeamOnPositiveHalf = true
        };
        await stack.RunComposeAsync(runner, CancellationToken.None, "up");

        if (change == "before-first-half")
            runner.EngineId = "B";
        if (change == "before-first-half" && expectedEngine is not null)
            await Assert.ThrowsAsync<InvalidOperationException>(() => udp.SendSimulatorControlAsync(firstHalfPacket, CancellationToken.None));
        else
            await udp.SendSimulatorControlAsync(firstHalfPacket, CancellationToken.None);

        if (change == "before-second-half")
            runner.EngineId = "B";
        if (change != "unchanged" && expectedEngine is not null)
            await Assert.ThrowsAsync<InvalidOperationException>(() => udp.PrepareSecondHalfAsync(secondHalf, CancellationToken.None));
        else
        {
            await udp.PrepareSecondHalfAsync(secondHalf, CancellationToken.None);
            await udp.PrepareSecondHalfAsync(secondHalf, CancellationToken.None);
        }

        Assert.Equal(expectedSends, runner.Placements.Count);
        if (expectedEngine is not null)
            Assert.All(runner.Placements, call => Assert.Equal("A", call.EngineId));
        if (expectedSends >= 1)
            Assert.Equal(Convert.ToBase64String(firstHalfPacket), runner.Placements[0].Payload);
        if (expectedSends == 2)
        {
            var packet = SimulatorCommand.Parser.ParseFrom(Convert.FromBase64String(runner.Placements[1].Payload));
            Assert.Equal(expectedEngine is null ? 22 : 0, packet.Control.TeleportRobot.Count);
            Assert.Equal(0f, packet.Control.TeleportBall.X);
            Assert.Equal(0f, packet.Control.TeleportBall.Y);
            Assert.Equal(0f, packet.Control.TeleportBall.Z);
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("goal_valid")]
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
        var goalDispatch = scenario == "goal_valid";
        var transferService = goalDispatch ? ComposeSimulationStack.GoalDispatchService : "development-udp-transfer";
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

        Task<string> Verify() => goalDispatch
            ? WindowsDevelopmentMatch.VerifyPlacementOwnershipAsync(stack, runner, images, cancellation.Token)
            : WindowsDevelopmentMatch.VerifyOfficialPlacementTargetAsync(stack, runner, images, cancellation.Token);
        if (scenario is "valid" or "goal_valid")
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
                stack.RunId, new RecordingLogger<WindowsOfficialOutPlacement>(), new WindowsMatchMcapArchiveEvidence());

            Task Observe() => placement.ObserveAsync(sample, cancellation.Token);
            if (scenario == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Observe);
            else
                await Assert.ThrowsAsync<InvalidOperationException>(Observe);
        }
    }

    [Theory]
    [InlineData("stopped_oneoff_same_project", false, true)]
    [InlineData("stopped_oneoff_same_project", true, true)]
    [InlineData("same_service_other_project", false, true)]
    [InlineData("same_service_other_project", true, true)]
    [InlineData("same_run_noncompose_without_project", false, true)]
    [InlineData("same_run_noncompose_without_project", true, true)]
    [InlineData("duplicate_regular_service", false, false)]
    [InlineData("duplicate_regular_service", true, false)]
    [InlineData("missing_required_service", false, false)]
    [InlineData("missing_required_service", true, false)]
    [InlineData("missing_oneoff_label", false, false)]
    [InlineData("missing_oneoff_label", true, false)]
    [InlineData("missing_service_label", false, false)]
    [InlineData("missing_service_label", true, false)]
    [InlineData("inspect_oneoff", false, false)]
    [InlineData("inspect_oneoff", true, false)]
    [InlineData("inspect_malformed_oneoff", false, false)]
    [InlineData("inspect_malformed_oneoff", true, false)]
    public async Task BatchedOwnershipSnapshotMatchesComposeServiceContainersOnly(
        string scenario, bool goalDispatch, bool expectedSuccess)
    {
        var stack = new ComposeSimulationStack("duck-match", "fixture.yml", "fake-docker", "desktop-linux",
            windowsMatchEngineId: "A");
        var transferService = goalDispatch ? ComposeSimulationStack.GoalDispatchService : "development-udp-transfer";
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

        Task<string> Verify() => goalDispatch
            ? WindowsDevelopmentMatch.VerifyPlacementOwnershipAsync(stack, runner, images, CancellationToken.None)
            : WindowsDevelopmentMatch.VerifyOfficialPlacementTargetAsync(stack, runner, images, CancellationToken.None);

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

    private sealed class PlacementComposeRunner : IComposeCommandRunner
    {
        internal string EngineId { get; set; } = "A";
        internal List<(string EngineId, string Payload)> Placements { get; } = [];

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Assert.Equal("fake-docker", executable);
            Assert.Equal(new[] { "--context", "desktop-linux" }, arguments.Take(2));
            var output = arguments.Skip(2).ToArray() switch
            {
                ["context", "inspect", "--format", _, "desktop-linux"] => "npipe:////./pipe/dockerDesktopLinuxEngine",
                ["info", "--format", _] => $"{EngineId}|linux|amd64|29.1.0|Docker Desktop",
                ["compose", "--project-name", "duck-match", "--file", "fixture.yml", "up"] => "",
                ["compose", "--project-name", "duck-match", "--file", "fixture.yml", "exec", "-T",
                    "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                    "--send-simulator-control", var datagram] => RecordPlacement(datagram),
                _ => throw new NotSupportedException("Unexpected Docker CLI command in the placement test.")
            };
            return Task.FromResult(new ComposeCommandResult(0, output, ""));
        }

        private string RecordPlacement(string datagram)
        {
            Placements.Add((EngineId, datagram));
            return "";
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task SimulatorControlUsesTheOwnedTransferExecutableAndPreservesTheDatagram()
    {
        var packet = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(false);
        var udp = new ComposeMatchUdp((_, arguments) =>
        {
            Assert.Equal(new[]
            {
                "exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                "--send-simulator-control", Convert.ToBase64String(packet),
            }, arguments);
            return Task.FromResult(string.Empty);
        });
        await udp.SendSimulatorControlAsync(packet, CancellationToken.None);
    }

    [Theory]
    [InlineData(1060000, 5000000, true)]
    [InlineData(3000000, 5000000, false)]
    [InlineData(1060000, 1060000, false)]
    public async Task GoalOwnershipHasIndependentBudgetAndHonorsMatchCutoff(long elapsed, long matchEnd, bool succeeds)
    {
        var clock = new KickoffTestClock();
        Task<(string Transfer, RefereeMatchDeadline Recheck)> Verify() =>
            WindowsDevelopmentMatch.VerifyGoalOwnershipAsync(_ =>
            {
                clock.Microseconds = elapsed;
                return Task.FromResult("owned-transfer");
            }, clock, new(clock, 0, TimeSpan.FromMicroseconds(matchEnd)), CancellationToken.None);

        if (!succeeds)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => Verify());
            return;
        }
        var result = await Verify();
        Assert.Equal("owned-transfer", result.Transfer);
        Assert.Equal(elapsed, result.Recheck.StartedAt);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Recheck.Remaining);
    }

    [Theory]
    [InlineData("BLOCKED", "ball away from placement pos", 0, true)]
    [InlineData("READY_AUTO", "ball away from placement pos", 0, false)]
    [InlineData("BLOCKED", "bots too close", 0, false)]
    [InlineData("BLOCKED", "ball away from placement pos", 1, false)]
    public void GoalCenterRequiresMatchingGcPlacementBlock(string actionState, string issue, float x, bool eligible)
    {
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 11, YellowScore: 1, YellowTeamName: "Yellow",
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_FIRST_HALF", NextCommand: "KICKOFF", NextCommandForTeam: "BLUE",
            BlueScore: 0, YellowScore: 1, PlacementX: 0, PlacementY: 0, YellowTeamName: "Yellow");
        var state = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF", null,
            [new("NEXT_COMMAND", "BLUE", actionState, true, [issue])], "KICKOFF", "BLUE", 0, 1, x, 0);
        var official = udp with { Command = Referee.Types.Command.BallPlacementBlue };
        Assert.False(WindowsGoalPlacementObservation.IsBlockedAtCenter(
            new(1, official, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, api), state, "BLUE"));
        var observed = new RefereeLifecycleObservation(1, udp with
        {
            PacketTimestamp = 100, Stage = Referee.Types.Stage.NormalFirstHalf,
        }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api);
        Assert.Equal(eligible, WindowsGoalPlacementObservation.IsBlockedAtCenter(observed, state, "BLUE"));
        var pending = new WindowsGoalPlacementEvidence(0, 1, "BLUE", observed.Udp);
        var fresh = observed with { RequestSequence = 2, Udp = observed.Udp with { PacketTimestamp = 101 } };
        Assert.Equal(eligible, WindowsGoalPlacementObservation.IsMatchingRecheck(
            observed, fresh, observed.Udp, pending, state));
        Assert.False(WindowsGoalPlacementObservation.IsMatchingRecheck(observed,
            fresh with { Udp = fresh.Udp with { BlueScore = 1 } }, observed.Udp, pending, state));
        Assert.False(WindowsGoalPlacementObservation.IsMatchingRecheck(observed,
            fresh with { Udp = fresh.Udp with { Stage = Referee.Types.Stage.NormalSecondHalf } },
            observed.Udp, pending, state));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void YellowGoalCenterAndBlueKickoffAreIndependentEvidence(bool alreadyRunning)
    {
        var baseline = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 10,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100);
        var witness = new WindowsGoalPlacementObservation(baseline);
        var stop = baseline with { Command = Referee.Types.Command.Stop, CommandCounter = 11,
            PacketTimestamp = 110, YellowScore = 1, NextCommand = Referee.Types.Command.PrepareKickoffBlue };
        var stopApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_FIRST_HALF", NextCommand: "KICKOFF", NextCommandForTeam: "BLUE",
            BlueScore: 0, YellowScore: 1, PlacementX: 0, PlacementY: 0);
        Assert.True(witness.Observe(new(1, stop, "Stop", "Stop", "NORMAL_FIRST_HALF", null, stopApi)));
        witness.RecordBaseline(new(1, 0, 1, [new(1500, 0)]));
        witness.RecordCenterSample(new(2, 0, 1, [new(0, 0)]));
        Assert.Null(Assert.Single(witness.Events).Center);
        witness.RecordCenterSample(new(3, 0, 2, [new(0, 0)]));
        Assert.NotNull(Assert.Single(witness.Events).Center);
        Assert.Null(Assert.Single(witness.Events).NormalStart);
        var prepare = stop with { Command = Referee.Types.Command.PrepareKickoffBlue,
            CommandCounter = 12, PacketTimestamp = 120 };
        var prepareApi = stopApi with { Command = GameControllerCommandKind.Kickoff,
            Phase = GameControllerMatchPhase.Kickoff, PhaseForTeam = "BLUE", CommandForTeam = "BLUE" };
        witness.Observe(new(2, prepare, "Kickoff", "Kickoff", "NORMAL_FIRST_HALF", null, prepareApi));
        Assert.Null(Assert.Single(witness.Events).NormalStart);
        var start = prepare with { Command = Referee.Types.Command.NormalStart, CommandCounter = 13, PacketTimestamp = 130, StageTimeLeftMicroseconds = 10 };
        witness.Observe(new(3, start, "NormalStart", "Kickoff", "NORMAL_FIRST_HALF", null,
            prepareApi with { Command = GameControllerCommandKind.NormalStart, CommandForTeam = "UNKNOWN",
                Phase = alreadyRunning ? GameControllerMatchPhase.Running : GameControllerMatchPhase.Kickoff }));
        Assert.Equal(start, Assert.Single(witness.Events).NormalStart);
        var runningApi = prepareApi with { Command = GameControllerCommandKind.NormalStart, Phase = GameControllerMatchPhase.Running };
        var running = start with { PacketTimestamp = 140, StageTimeLeftMicroseconds = 10 };
        witness.Observe(new(4, running, "NormalStart", "Running", "NORMAL_FIRST_HALF", null, runningApi));
        Assert.Null(Assert.Single(witness.Events).ClockDecreased);
        var decreased = running with { PacketTimestamp = 150, StageTimeLeftMicroseconds = 9 };
        witness.Observe(new(5, decreased, "NormalStart", "Running", "NORMAL_FIRST_HALF", null, runningApi));
        Assert.Equal(decreased, Assert.Single(witness.Events).ClockDecreased);
    }

    [Theory]
    [InlineData(true, "sha256:other", false)]
    [InlineData(true, null, false)]
    [InlineData(true, "sha256:transfer", true)]
    [InlineData(false, null, true)]
    public void StartupImageGateRequiresGoalHelperToShareTheRunningTransferImage(bool enabled, string? helperId, bool accepted)
    {
        var transfer = WindowsMatchRunningImageEvidence.Begin("development-udp-transfer", null) with { RuntimeImage = "sha256:transfer" };
        var helper = WindowsMatchRunningImageEvidence.Begin(ComposeSimulationStack.GoalDispatchService, null) with { RuntimeImage = helperId };
        WindowsMatchRunningImageEvidence[] images = enabled ? [transfer, helper] : [transfer];
        if (accepted)
            WindowsDevelopmentMatch.EnsureGoalHelperUsesTransferImage(enabled, images);
        else
            Assert.Throws<InvalidOperationException>(() => WindowsDevelopmentMatch.EnsureGoalHelperUsesTransferImage(enabled, images));
    }

    [Fact]
    public void GoalDispatchUsesExistingHelperWithoutCreatingAContainer()
    {
        var target = new WindowsDevelopmentMatch.GoalCenterTarget("helper-id", "pid:[123]");
        var guard = new GoalCenterDispatch(100, "gc", "Blue", "Yellow", 0, 1,
            Referee.Types.Stage.NormalFirstHalf, 2, 90, Referee.Types.Command.PrepareKickoffBlue);
        var args = target.CreateArguments(guard, [1, 2, 3]);
        Assert.Equal(new[]
        {
            "exec", "-i", "--env", "DUCK_GOAL_SIMULATOR_PID_NAMESPACE=pid:[123]", "helper-id",
            "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll", GoalCenterDispatch.Option,
        }, args[..8]);
        Assert.DoesNotContain("--env", WindowsDevelopmentMatch.CreateOfficialPlacementCommand("transfer-id", [1, 2, 3]));
    }

    [Fact]
    public async Task GoalCenterPermissionBudgetStartsWhenParentGrantsItAndRemainsWithinHelperLimit()
    {
        var clock = new KickoffTestClock();
        var readyWriter = new AdvancingGoalCenterWriter(clock, TimeSpan.FromMilliseconds(100));
        var referee = GoalCenterStopPacket().ToByteArray();
        var parsed = Referee.Parser.ParseFrom(referee);
        Assert.Equal("gc", parsed.SourceIdentifier);
        Assert.Equal("Blue", parsed.Blue.Name);
        Assert.Equal("Yellow", parsed.Yellow.Name);
        Assert.Equal(101UL, parsed.PacketTimestamp);
        Assert.Equal(Referee.Types.Stage.NormalFirstHalf, parsed.Stage);
        Assert.Equal(Referee.Types.Command.Stop, parsed.Command);
        Assert.Equal(2U, parsed.CommandCounter);
        Assert.Equal(90UL, parsed.CommandTimestamp);
        Assert.Equal(Referee.Types.Command.PrepareKickoffBlue, parsed.NextCommand);
        Assert.Equal(0f, parsed.DesignatedPosition.X);
        Assert.Equal(0f, parsed.DesignatedPosition.Y);
        var sends = 0;
        var guard = new GoalCenterDispatch(100, "gc", "Blue", "Yellow", 0, 0,
            Referee.Types.Stage.NormalFirstHalf, 2, 90, Referee.Types.Command.PrepareKickoffBlue);

        var evidence = await guard.RunWithPermissionAsync(new StringReader("10000000\n"), readyWriter,
            _ =>
            {
                // The referee receive occurs 850 ms after the parent permission arrives.
                clock.Microseconds += 850_000;
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(referee);
            }, () => null, (beforeSend, _) =>
            {
                if (beforeSend() is { } rejected) return Task.FromResult(rejected);
                sends++;
                return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed",
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMilliseconds(1), 4, null));
            }, clock, CancellationToken.None);

        Assert.Equal("local_send_completed", evidence.Result);
        Assert.Equal(1, sends);
        Assert.Equal(100, evidence.GoalCenterPermissionWaitMilliseconds);
        Assert.Equal(1000, evidence.GoalCenterParentBudgetMilliseconds);
        Assert.Equal(900, evidence.GoalCenterEffectiveBudgetMilliseconds);
        Assert.Equal(850, evidence.GoalCenterRefereeWaitMilliseconds);
    }

    [Fact]
    public async Task ExplicitMissingGoalCenterPermissionIsDistinctFromUnknownSendOutcome()
    {
        var guard = new GoalCenterDispatch(100, "gc", "Blue", "Yellow", 0, 0,
            Referee.Types.Stage.NormalFirstHalf, 2, 90, Referee.Types.Command.PrepareKickoffBlue);
        var evidence = await guard.RunWithPermissionAsync(new StringReader(""), TextWriter.Null,
            _ => throw new InvalidOperationException("A missing permission must not receive UDP."),
            () => null, (_, _) => throw new InvalidOperationException("A missing permission must not send."),
            new KickoffTestClock(), CancellationToken.None);
        var serialized = JsonSerializer.Serialize(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var explicitNoSend = WindowsDevelopmentMatch.ResolveGoalCenterSendResult(
            new ComposeCommandResult(0, serialized, ""), 4);
        var unknown = WindowsDevelopmentMatch.ResolveGoalCenterSendResult(
            new ComposeCommandResult(125, "", ""), 4);

        Assert.Equal("goal_center_permission_missing", explicitNoSend.Result);
        Assert.Equal("local_send_not_confirmed", unknown.Result);
    }

    [Theory]
    [InlineData("goal_center_permission_missing", 2)]
    [InlineData("goal_center_deadline_expired", 2)]
    [InlineData("goal_center_referee_changed", 1)]
    [InlineData("local_send_not_confirmed", 1)]
    [InlineData("local_send_completed", 1)]
    public async Task StandardMatchObservationRetriesOnlyFreshSameScoreStopsAfterExplicitNoSend(
        string firstResult, int expectedAttempts)
    {
        var baseline = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 10,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100, BlueScore: 0, YellowScore: 0,
            BlueTeamName: "Blue", YellowTeamName: "Yellow", SourceIdentifier: "gc");
        var stop = baseline with
        {
            Command = Referee.Types.Command.Stop, CommandCounter = 11, PacketTimestamp = 110,
            YellowScore = 1, CommandTimestamp = 109, NextCommand = Referee.Types.Command.PrepareKickoffBlue,
        };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_FIRST_HALF", NextCommand: "KICKOFF", NextCommandForTeam: "BLUE",
            BlueScore: 0, YellowScore: 1, PlacementX: 0, PlacementY: 0,
            BlueTeamName: "Blue", YellowTeamName: "Yellow");
        var initial = new RefereeLifecycleObservation(1, stop, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api);
        var dispatchStarts = 0;
        var stateChecks = 0;
        var witness = new WindowsGoalPlacementObservation(baseline);

        async Task ObserveStandardEntry(RefereeLifecycleObservation sample, CancellationToken token)
        {
            witness.Observe(sample);
            var attempt = await WindowsDevelopmentMatch.TryBeginGoalCenterAttemptAsync(witness, baseline, sample,
                _ => { stateChecks++; return Task.FromResult(true); }, token);
            if (attempt is not null)
            {
                dispatchStarts++;
                witness.RecordSend(new(firstResult, null, null, null, null));
            }
        }

        await WindowsDevelopmentMatch.ObserveMatchPlacementsAsync(initial, null, true,
            ObserveStandardEntry, CancellationToken.None);
        // Re-reading the same STOP cannot authorize a duplicate attempt.
        await WindowsDevelopmentMatch.ObserveMatchPlacementsAsync(initial, null, true,
            ObserveStandardEntry, CancellationToken.None);
        // A genuinely new, same-score STOP is allowed only after a known no-send.
        var freshStop = initial with { RequestSequence = 2, Udp = stop with { PacketTimestamp = 111 } };
        await WindowsDevelopmentMatch.ObserveMatchPlacementsAsync(freshStop, null, true,
            ObserveStandardEntry, CancellationToken.None);

        Assert.Equal(expectedAttempts, dispatchStarts);
        Assert.Equal(expectedAttempts, stateChecks);
    }

    [Theory]
    [InlineData(449_000, true)]
    [InlineData(450_000, false)]
    [InlineData(451_000, false)]
    public async Task GoalCenterDispatchDoesNotExtendParentDeadlineAcrossDelayedPermission(long refereeDelayUs, bool expectedSend)
    {
        var clock = new AdvancingBeforeReadyClock(250_000);
        var sends = 0;
        var guard = new GoalCenterDispatch(100, "gc", "Blue", "Yellow", 0, 0,
            Referee.Types.Stage.NormalFirstHalf, 2, 90, Referee.Types.Command.PrepareKickoffBlue);
        var evidence = await guard.RunWithPermissionAsync(new AdvancingGoalCenterReader(clock, 150_000, "06000000\n"),
            TextWriter.Null,
            _ =>
            {
                clock.Microseconds += refereeDelayUs;
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(GoalCenterStopPacket().ToByteArray());
            }, () => null, (beforeSend, _) =>
            {
                if (beforeSend() is { } rejected) return Task.FromResult(rejected);
                sends++;
                return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed",
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 4, null));
            }, clock, CancellationToken.None);

        Assert.Equal(expectedSend ? "local_send_completed" : "goal_center_deadline_expired", evidence.Result);
        Assert.Equal(expectedSend ? 1 : 0, sends);
        Assert.Equal(150, evidence.GoalCenterPermissionWaitMilliseconds);
        Assert.Equal(600, evidence.GoalCenterParentBudgetMilliseconds);
        Assert.Equal(450, evidence.GoalCenterEffectiveBudgetMilliseconds);
    }

    [Fact]
    public async Task GoalCenterDispatchKeepsOneSecondHelperLimitWhenParentGrantIsLonger()
    {
        var clock = new AdvancingBeforeReadyClock(250_000);
        var sends = 0;
        var guard = new GoalCenterDispatch(100, "gc", "Blue", "Yellow", 0, 0,
            Referee.Types.Stage.NormalFirstHalf, 2, 90, Referee.Types.Command.PrepareKickoffBlue);
        var evidence = await guard.RunWithPermissionAsync(new StringReader("10000000\n"), TextWriter.Null,
            _ =>
            {
                clock.Microseconds += 751_000;
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(GoalCenterStopPacket().ToByteArray());
            }, () => null, (beforeSend, _) =>
            {
                if (beforeSend() is { } rejected) return Task.FromResult(rejected);
                sends++;
                return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed",
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 4, null));
            }, clock, CancellationToken.None);

        Assert.Equal("goal_center_deadline_expired", evidence.Result);
        Assert.Equal(0, sends);
        Assert.Equal(0d, evidence.GoalCenterPermissionWaitMilliseconds);
        Assert.Equal(1000d, evidence.GoalCenterParentBudgetMilliseconds);
        Assert.Equal(750d, evidence.GoalCenterEffectiveBudgetMilliseconds);
    }

    [Fact]
    public async Task GoalCenterTimingSeparatesRefereeWaitUdpCallAndParentResultReceipt()
    {
        var clock = new AdvancingBeforeReadyClock(250_000);
        var guard = new GoalCenterDispatch(100, "gc", "Blue", "Yellow", 0, 0,
            Referee.Types.Stage.NormalFirstHalf, 2, 90, Referee.Types.Command.PrepareKickoffBlue);
        var evidence = await guard.RunWithPermissionAsync(new AdvancingGoalCenterReader(clock, 50_000, "10000000\n"),
            TextWriter.Null,
            _ =>
            {
                clock.Microseconds += 100_000;
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(GoalCenterStopPacket().ToByteArray());
            }, () => null, (beforeSend, _) =>
            {
                if (beforeSend() is { } rejected) return Task.FromResult(rejected);
                clock.Microseconds += 200_000;
                return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed",
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMilliseconds(1), 4, null));
            }, clock, CancellationToken.None);

        Assert.Equal("local_send_completed", evidence.Result);
        Assert.Equal(100, evidence.GoalCenterRefereeWaitMilliseconds);
        Assert.Equal(200, evidence.GoalCenterUdpSendProcessingMilliseconds);
        Assert.Equal(600_000, clock.Microseconds);

        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var trace = new WindowsGoalCenterTrace("run", logger);
        trace.Report(new WindowsGoalPlacementEvidence(0, 1, "BLUE", GoalCenterStopSnapshot()),
            "dispatch", "result_received", elapsedMs: 600,
            parentResultReceivedMs: 600,
            refereeWaitMs: evidence.GoalCenterRefereeWaitMilliseconds,
            udpSendProcessingMs: evidence.GoalCenterUdpSendProcessingMilliseconds, force: true);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("parent_result_received_ms=600", entry, StringComparison.Ordinal);
        Assert.Contains("referee_wait_ms=100", entry, StringComparison.Ordinal);
        Assert.Contains("udp_send_processing_ms=200", entry, StringComparison.Ordinal);

        trace.Report(new WindowsGoalPlacementEvidence(0, 1, "BLUE", GoalCenterStopSnapshot()),
            "dispatch", "docker_exec_started", force: true);
        Assert.Contains(logger.Entries, line => line.Contains(
            "phase=dispatch reason=docker_exec_started", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0L, 100, 100_001L, 100d)]
    [InlineData(250_000L, 1000, 750_001L, 750d)]
    public async Task GoalCenterDeadlinesAreRecheckedAfterSocketPreparationBeforeUdpSend(
        long beforeReadyUs, int parentBudgetMilliseconds, long socketPreparationUs, double expectedBudgetMilliseconds)
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
        var clock = new AdvancingBeforeReadyClock(beforeReadyUs);
        var guard = new GoalCenterDispatch(100, "gc", "Blue", "Yellow", 0, 0,
            Referee.Types.Stage.NormalFirstHalf, 2, 90, Referee.Types.Command.PrepareKickoffBlue);
        var datagram = new byte[] { 1, 2, 3, 4 };
        var permissionTicks = TimeSpan.FromMilliseconds(parentBudgetMilliseconds).Ticks;

        var evidence = await guard.RunWithPermissionAsync(new StringReader($"{permissionTicks:D8}\n"), TextWriter.Null,
            _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(GoalCenterStopPacket().ToByteArray()),
            () => null,
            (beforeSend, token) => SimulatorControlDatagramSender.SendAsync(datagram, endpoint, token, () =>
            {
                // Sender invokes this guard after it has prepared the socket and immediately
                // before the real SendAsync call.
                clock.Microseconds += socketPreparationUs;
                return beforeSend();
            }), clock, CancellationToken.None);

        Assert.Equal("goal_center_deadline_expired", evidence.Result);
        Assert.Equal(expectedBudgetMilliseconds, evidence.GoalCenterEffectiveBudgetMilliseconds);
        Assert.Null(evidence.SendStartedAtUtc);
        Assert.Null(evidence.GoalCenterUdpSendProcessingMilliseconds);
        using var receiveTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await receiver.ReceiveAsync(receiveTimeout.Token));
    }

    private static Referee GoalCenterStopPacket() => new()
    {
        SourceIdentifier = "gc",
        PacketTimestamp = 101,
        Stage = Referee.Types.Stage.NormalFirstHalf,
        Command = Referee.Types.Command.Stop,
        CommandCounter = 2,
        CommandTimestamp = 90,
        NextCommand = Referee.Types.Command.PrepareKickoffBlue,
        DesignatedPosition = new() { X = 0, Y = 0 },
        Blue = GoalCenterTeam("Blue"),
        Yellow = GoalCenterTeam("Yellow"),
    };

    private static Referee.Types.TeamInfo GoalCenterTeam(string name) => new()
    {
        Name = name, Score = 0, RedCards = 0, YellowCards = 0,
        Timeouts = 0, TimeoutTime = 0, Goalkeeper = 0,
    };

    private sealed class AdvancingGoalCenterWriter(KickoffTestClock clock, TimeSpan readyDelay) : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            clock.Microseconds += (long)readyDelay.TotalMilliseconds * 1_000;
            return Task.CompletedTask;
        }
    }

    private static RefereeCommandSnapshot GoalCenterStopSnapshot() => new(
        Referee.Types.Command.Stop, 2, YellowTeamName: "Yellow", Stage: Referee.Types.Stage.NormalFirstHalf,
        PacketTimestamp: 101, BlueScore: 0, YellowScore: 1, NextCommand: Referee.Types.Command.PrepareKickoffBlue,
        CommandTimestamp: 90, BlueTeamName: "Blue", SourceIdentifier: "gc");

    private sealed class AdvancingBeforeReadyClock(long delayMicroseconds) : KickoffTestClock
    {
        private bool first = true;
        public override long GetTimestamp()
        {
            var value = base.GetTimestamp();
            if (first)
            {
                first = false;
                Microseconds += delayMicroseconds;
            }
            return value;
        }
    }

    private sealed class AdvancingGoalCenterReader(KickoffTestClock clock, long delayMicroseconds, string input) : TextReader
    {
        private readonly StringReader reader = new(input);

        public override ValueTask<int> ReadBlockAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            clock.Microseconds += delayMicroseconds;
            return reader.ReadBlockAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public void OfficialPlacementUsesItsSeparateEvidenceArgument()
    {
        byte[] packet = [9, 8, 7];

        var arguments = WindowsDevelopmentMatch.CreateOfficialPlacementCommand("owned-transfer", packet);

        Assert.Equal(new[]
        {
            "exec", "owned-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
            SimulatorControlDatagramSender.EvidenceSendOption, Convert.ToBase64String(packet),
        }, arguments);
        Assert.NotEqual("--send-simulator-control", SimulatorControlDatagramSender.EvidenceSendOption);
    }

    [Fact]
    public async Task LegacyControlOptionStaysSilentWhileEvidenceOptionWritesPlacementReceipt()
    {
        var payload = Convert.ToBase64String(new byte[] { 9, 8, 7 });
        var assembly = typeof(SimulatorControlDatagramSender).Assembly.Location;

        var legacy = await RunTransferCommandAsync(assembly, "--send-simulator-control", payload);
        var placement = await RunTransferCommandAsync(assembly,
            SimulatorControlDatagramSender.EvidenceSendOption, payload);

        Assert.Equal(0, legacy.ExitCode);
        Assert.Equal("", legacy.StandardOutput);
        Assert.Equal(0, placement.ExitCode);
        using var receipt = JsonDocument.Parse(placement.StandardOutput);
        Assert.Equal("local_send_completed", receipt.RootElement.GetProperty("result").GetString());
        Assert.Equal(3, receipt.RootElement.GetProperty("sentBytes").GetInt32());
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunTransferCommandAsync(
        string assembly, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(assembly);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start transfer CLI.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await standardOutput, await standardError);
    }

    [Fact]
    public void WindowsFixtureReusesShortMatchButSetsTheCurrentTeamAndKickoffTimeout()
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-");
        var fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        try
        {
            var mounts = WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, fixtureRoot, "crane");
            Assert.Equal(3, mounts.Count);
            Assert.All(mounts, mount => Assert.StartsWith(output.FullName, mount.Source, StringComparison.Ordinal));
            var configuration = File.ReadAllText(Path.Combine(output.FullName, "ssl-game-controller.yaml"));
            Assert.Contains("half-duration: 45s", configuration, StringComparison.Ordinal);
            Assert.Contains("prepare-timeout: 3s", configuration, StringComparison.Ordinal);
            using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(output.FullName, "state-store.json.stream")));
            Assert.Equal("crane", state.RootElement.GetProperty("state").GetProperty("teamState").GetProperty("YELLOW")
                .GetProperty("name").GetString());
            Assert.Equal("NORMAL_FIRST_HALF_PRE", state.RootElement.GetProperty("state").GetProperty("stage").GetString());
        }
        finally
        {
            output.Delete(recursive: true);
        }
    }

    private static RefereeLifecycleObservation Sample(ulong packet, int seconds, string phase = "Running",
        string stage = "NORMAL_FIRST_HALF") =>
        new((long)packet,
            new(Referee.Types.Command.NormalStart, 5, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: packet),
            "NormalStart", phase, stage, TimeSpan.FromSeconds(seconds));

    private static RuntimeVisionHealthResponse Health(long decoded, long sent, int ageSeconds = 1) =>
        new(decoded, false,
            new(null, "vision", 1, "", null, null, "127.0.0.1:12345", decoded, 0,
                DateTimeOffset.UtcNow, TimeSpan.FromSeconds(ageSeconds), DiagnosticDecodeStatus.Succeeded, false, "Unattributed"),
            []) { TrackerOutput = new("sim", sent, 0, (uint)sent, 1, 1, DateTimeOffset.UtcNow) };

    private sealed class RecordingLogger<T>(Action<string>? onLog = null) : ILogger<T>
    {
        internal List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var entry = formatter(state, exception);
            Entries.Add(entry);
            onLog?.Invoke(entry);
        }
    }

    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new InvalidOperationException("synthetic logger failure");
    }

    private class KickoffTestClock : TimeProvider
    {
        public long Microseconds { get; set; }
        public override long TimestampFrequency => 1_000_000;
        public override long GetTimestamp() => Microseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Microseconds * 10);
    }

    private sealed class KickoffDeadlineTestClock : KickoffTestClock
    {
        private Action? fire;
        private readonly Dictionary<TimeSpan, Action> timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            fire = () => callback(state);
            timers[dueTime] = fire;
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        internal void FireLatestDeadline() => fire!();
        internal void FireDeadline(TimeSpan budget) => timers[budget]();
    }

    private sealed class DiagnosticControlClient(GameControllerContinuationState? state, IGameControllerControlClient inner)
        : IGameControllerControlClient
    {
        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(state);

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
            inner.SendContinueActionAsync(action, cancellationToken);
    }

    [Theory]
    [InlineData("gc", true)]
    [InlineData("other", false)]
    public async Task OfficialRecheckReplaysOnlySameMatchPostGame(string source, bool replays)
    {
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 4, "Yellow",
            Referee.Types.Stage.NormalSecondHalf, 100, BlueTeamName: "Blue", SourceIdentifier: "gc");
        var terminal = initial with { Stage = Referee.Types.Stage.PostGame, PacketTimestamp = 101, SourceIdentifier = source };
        const string output = """
            {"matchState":{"stage":"POST_GAME","command":{"type":"STOP"},"gameState":{"type":"STOP"},
                "teamState":{"BLUE":{"name":"Blue","goals":0},"YELLOW":{"name":"Yellow","goals":0}}}}
            """;
        var api = new GameControllerStateClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(new RefereeDriverNetworkAdapterTests.RecordingWebSocket(output)));
        var observations = new ComposeRefereeObservation(new DiagnosticRefereeSource(terminal,
            terminal with { PacketTimestamp = 102 }), api, "Yellow");

        var recheck = await observations.ReadPlacementRecheckAsync(initial, 4, CancellationToken.None);

        Assert.Equal(replays, observations.HasPendingPostGame);
        var next = await observations.WaitForNextAsync(4, CancellationToken.None);
        if (replays)
            Assert.Same(recheck, next);
        else
            Assert.Equal(102UL, next.Udp.PacketTimestamp);
    }

    [Fact]
    public async Task OfficialPlacementRecheckDeliversOnlyTimelyPostGameToMatchTermination()
    {
        var clock = new KickoffTestClock();
        var budget = TimeSpan.FromSeconds(1);
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 2, "Yellow",
            Referee.Types.Stage.NormalSecondHalf, 100, BlueTeamName: "Blue", SourceIdentifier: "gc");
        var placement = initial with
        {
            Command = Referee.Types.Command.BallPlacementYellow, CommandCounter = 3, PacketTimestamp = 101,
            OfficialPlacementEventId = "3:BallPlacementYellow", NextCommand = Referee.Types.Command.DirectFreeYellow,
            DesignatedPositionX = 1000, DesignatedPositionY = 2000,
        };
        var terminal = initial with
        {
            Command = Referee.Types.Command.Halt, CommandCounter = 4, PacketTimestamp = 102,
            Stage = Referee.Types.Stage.PostGame,
        };
        var referee = new FinitePlacementRefereeSource(new([placement, terminal]));
        const string placementState = """
            {"matchState":{"stage":"NORMAL_SECOND_HALF","command":{"type":"BALL_PLACEMENT","forTeam":"YELLOW"},
                "gameState":{"type":"BALL_PLACEMENT","forTeam":"YELLOW"},"placementPos":{"x":1,"y":2},
                "nextCommand":{"type":"DIRECT","forTeam":"YELLOW"},
                "teamState":{"BLUE":{"name":"Blue","goals":0},"YELLOW":{"name":"Yellow","goals":0}}}}
            """;
        const string terminalState = """
            {"matchState":{"stage":"POST_GAME","command":{"type":"HALT"},"gameState":{"type":"HALT"},
                "teamState":{"BLUE":{"name":"Blue","goals":0},"YELLOW":{"name":"Yellow","goals":0}}}}
            """;
        var reads = 0;
        var api = new GameControllerStateClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(++reads == 1
                ? new RefereeDriverNetworkAdapterTests.RecordingWebSocket(placementState)
                : new RefereeDriverNetworkAdapterTests.RecordingWebSocket(terminalState,
                    afterReceive: () => clock.Microseconds = 999_999,
                    closeOutput: () => { clock.Microseconds = 1_000_001; return Task.CompletedTask; })),
            timeProvider: clock);
        var observation = new ComposeRefereeObservation(referee, api, "Yellow");
        var current = new GameControllerContinuationState("BallPlacement", "BallPlacement", "NORMAL_SECOND_HALF",
            null, [], "DIRECT", "YELLOW", 0, 0, 1, 2);
        var control = new DiagnosticControlClient(current, new GameControllerWebSocketControlClient(
            GameControllerWebSocketControlClient.DefaultEndpoint, (_, _) => throw new InvalidOperationException("Unexpected GC send."), (_, _) => { }));
        var ownershipChecks = 0;
        var official = WindowsDevelopmentMatch.CreateOfficialPlacement(initial, observation,
            _ => { ownershipChecks++; return Task.FromResult("transfer"); }, _ => Task.FromResult<GameControllerContinuationState?>(current),
            (_, _, _) => throw new InvalidOperationException("Unexpected simulator send."), "run-test",
            new RecordingLogger<WindowsOfficialOutPlacement>(), new WindowsMatchMcapArchiveEvidence());
        var driver = new RefereeDriverFixture(referee, control, observation);

        var result = await driver.ContinueMatchUntilPostGameAsync(initial, budget, CancellationToken.None,
            official.ObserveAsync, null, new RefereeMatchDeadline(clock, 0, budget));

        Assert.Equal(RefereeMatchTerminationKind.PostGame, result.Kind);
        Assert.Equal(terminal, result.LastSnapshot);
        Assert.Equal(1, ownershipChecks);
        Assert.Equal(2, reads);
        Assert.False(referee.WaitedForAnotherPacket);
    }

    private sealed class FinitePlacementRefereeSource(Queue<RefereeCommandSnapshot> packets) : IRefereeCommandSource
    {
        internal bool WaitedForAnotherPacket { get; private set; }

        public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previousCommandCounter,
            CancellationToken cancellationToken)
        {
            if (packets.TryDequeue(out var packet)) return packet;

            WaitedForAnotherPacket = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The referee stream contains no further packets.");
        }
    }

    private sealed class DiagnosticRefereeSource(params RefereeCommandSnapshot[] snapshots) : IRefereeCommandSource
    {
        private int index;

        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previousCommandCounter,
            CancellationToken cancellationToken) => ValueTask.FromResult(snapshots[Math.Min(index++, snapshots.Length - 1)]);
    }

    private sealed class FailingTextWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("stdout is unavailable");
    }

    private sealed class ImageInspectionRunner(
        string simulatorReference, string simulatorDefaultId, string simulatorPlatformId) : IComposeCommandRunner
    {
        internal List<string[]> Calls { get; } = [];

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            var call = arguments.ToArray();
            Calls.Add(call);
            if (call.Contains("info", StringComparer.Ordinal))
                return Task.FromResult(new ComposeCommandResult(0, "engine-id|linux|x86_64|29.9.1|Docker Desktop", ""));

            var reference = call[^1];
            var platformInspection = call.Contains("--platform", StringComparer.Ordinal);
            var imageId = reference == simulatorReference
                ? platformInspection ? simulatorPlatformId : simulatorDefaultId
                : $"sha256:{new string('d', 64)}";
            var repository = reference.Split('@', 2)[0];
            var colon = repository.LastIndexOf(':');
            var slash = repository.LastIndexOf('/');
            if (colon > slash)
                repository = repository[..colon];
            var transferBase = FixedMatchDocker.FixedImages.Single(image => image.Service == "transfer-base");
            var response = JsonSerializer.Serialize(new
            {
                Id = imageId,
                RepoDigests = new[] { reference == transferBase.Reference
                    ? transferBase.PinnedReference : $"{repository}@sha256:{new string('e', 64)}" },
                Os = "linux",
                Architecture = "amd64",
                Descriptor = new { digest = reference == transferBase.Reference
                    ? transferBase.PlatformDigest : $"sha256:{new string('f', 64)}" },
            });
            return Task.FromResult(new ComposeCommandResult(0, response, ""));
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }
}
