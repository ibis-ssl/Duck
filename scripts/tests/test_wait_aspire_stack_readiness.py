import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import MagicMock, patch
from urllib.error import HTTPError

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from wait_aspire_stack_readiness import (
    COMPARISON_HTTP_ENDPOINTS,
    COMPARISON_RESOURCES,
    REQUIRED_RESOURCES,
    probe_health,
    read_comparison_health,
    verify_owned_stack,
    wait_for_readiness,
    _read_vision_count,
)
from capture_tracker_vision_inputs import count_vision_receives, tracker_output_ports


class FakeClock:
    def __init__(self):
        self.now = 0.0

    def __call__(self):
        return self.now

    def sleep(self, seconds):
        self.now += seconds


class AspireStackReadinessTests(unittest.TestCase):
    def test_comparison_health_probe_preserves_decoded_response_body(self):
        response = MagicMock()
        response.__enter__.return_value.read.return_value = b'{"isReady":true,"sources":[]}'
        response.__enter__.return_value.status = 200
        with patch("wait_aspire_stack_readiness.urlopen", return_value=response):
            self.assertEqual(
                {"status": 200, "body": {"isReady": True, "sources": []}},
                read_comparison_health(39107, 0.5),
            )

    def test_tracker_input_parser_counts_successful_vision_socket_receives_only(self):
        trace = (
            'recvmsg(7<UDP:[0.0.0.0:10020]>, {msg_name=NULL}, 0) = 48\n'
            'recvfrom(8<UDP:[0.0.0.0:11010]>, "", 131072, 0, NULL, NULL) = 48\n'
            'recvfrom(7<UDP:[0.0.0.0:10020]>, "", 131072, 0, NULL, NULL) = -1 EAGAIN\n'
            'recvmmsg(7<UDP:[0.0.0.0:10020]>, msgvec, 16, 0, NULL) = 2\n'
        )
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "trace.txt"
            path.write_text(trace, encoding="utf-8")
            self.assertEqual(2, count_vision_receives(path))

    def test_tracker_output_parser_matches_successful_multicast_sends_to_source_ports(self):
        trace = (
            'sendto(12<UDP:[10.1.0.70:39265]>, ""..., 1024, 0, '
            '{sa_family=AF_INET, sin_port=htons(11010), sin_addr=inet_addr("224.5.23.2")}, 16) = 48\n'
            'sendto(12<UDP:[10.1.0.70:39265]>, ""..., 1024, 0, '
            '{sa_family=AF_INET, sin_port=htons(11010), sin_addr=inet_addr("224.5.23.2")}, 16) = -1 EAGAIN\n'
            'sendto(12<UDP:[10.1.0.70:39265]>, ""..., 1024, 0, '
            '{sa_family=AF_INET, sin_port=htons(11011), sin_addr=inet_addr("224.5.23.2")}, 16) = 48\n'
            'writev(13<UDP:[10.1.0.70:42495->224.5.23.2:11010]>, [{...}], 1) = 36\n'
        )
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "trace.txt"
            path.write_text(trace, encoding="utf-8")
            self.assertEqual({39265: 1, 42495: 1}, tracker_output_ports(path))

    def test_required_readiness_ports_match_the_default_apphost_resources(self):
        repository = Path(__file__).resolve().parents[2]
        apphost_dir = repository / "Testing" / "Duck.Testing.AppHost"
        apphost = "\n".join(
            (apphost_dir / filename).read_text(encoding="utf-8")
            for filename in ("Program.cs", "BaseSimulationResourceRegistration.cs")
        )

        for resource, port in REQUIRED_RESOURCES.items():
            self.assertRegex(apphost, rf"\b{port},\s+\"[^\"]+\",\s+\"{resource}\"")

        self.assertIn('Planner: "rvo2"', (apphost_dir / "apphost-match.yaml").read_text(encoding="utf-8"))
        self.assertIn('Planner: "visibility_graph"', (apphost_dir / "apphost-simulation.yaml").read_text(encoding="utf-8"))

    def test_workflow_gates_motion_acceptance_on_the_full_stack_readiness_probe(self):
        repository = Path(__file__).resolve().parents[2]
        workflow = (repository / ".github" / "workflows" / "dotnet-test.yml").read_text(encoding="utf-8-sig")
        readiness_marker = "id: aspire_full_stack_ready"
        self.assertIn(readiness_marker, workflow)
        readiness_start = workflow.index(readiness_marker)
        acceptance_start = workflow.index("- name: Run full-stack packet and active-motion acceptance")
        readiness_step = workflow[readiness_start:acceptance_start]
        acceptance_step = workflow[acceptance_start:]

        self.assertIn("scripts/wait_aspire_stack_readiness.py", readiness_step)
        self.assertIn('--stack-id "$stack_id"', readiness_step)
        self.assertIn("--timeout-seconds 300", readiness_step)
        self.assertIn('elif [[ "$apphost_mode" == "comparison" ]]', readiness_step)
        self.assertIn('expected_resources=(simulator game-controller crane duck referee-driver tracker-tigers tracker-erforce debug-host)', readiness_step)
        self.assertIn('readiness_deadline=$((SECONDS + 300))', readiness_step)
        self.assertIn('label=duck.aspire.resource=$resource', readiness_step)
        self.assertIn('mode-specific protocol acceptance is recorded separately', readiness_step)
        self.assertIn("Testing__Mode=comparison", workflow)
        self.assertIn("github.head_ref == 'task/issue51-aspire-006g1'", workflow)
        self.assertIn('"${GITHUB_HEAD_REF:-}" == "task/issue51-aspire-006g1"', workflow)
        self.assertIn('echo "apphost_mode=$apphost_mode" >> "$GITHUB_OUTPUT"', workflow)
        self.assertIn("steps.aspire_full_stack_start.outputs.apphost_mode != 'match'", workflow)
        self.assertIn("/health/comparison", (repository / "Tracker" / "Tracker.DebugHost" / "Program.cs").read_text(encoding="utf-8"))
        self.assertIn("steps.aspire_full_stack_ready.outcome == 'success'", acceptance_step)
        self.assertNotIn("ancestor=robocupssl/ssl-game-controller", readiness_step)

    def test_workflow_preserves_dotnet_comparison_evidence_after_acceptance(self):
        repository = Path(__file__).resolve().parents[2]
        workflow = (repository / ".github" / "workflows" / "dotnet-test.yml").read_text(encoding="utf-8-sig")
        capture_start = workflow.index("- name: Capture direct tracker Vision inputs")
        acceptance_start = workflow.index("- name: Run full-stack packet and active-motion acceptance")
        capture_step = workflow[capture_start:acceptance_start]
        self.assertIn("tracker-vision-inputs.json", capture_step)
        self.assertIn("steps.aspire_full_stack_ready.outcome == 'success'", capture_step)
        acceptance_end = workflow.index("- name: Preserve DCP comparison packet evidence", acceptance_start)
        acceptance_step = workflow[acceptance_start:acceptance_end]
        self.assertIn('if wait "$test_pid"; then', acceptance_step)
        self.assertIn('acceptance.exit-code', acceptance_step)
        self.assertIn("jq -e '.status == \"passed\"'", acceptance_step)
        preserve_start = workflow.index("- name: Preserve DCP comparison packet evidence")
        preserve_step = workflow[preserve_start:]
        self.assertIn('cp "$acceptance_result" "$results_dir/tracker-vision-inputs.json"', preserve_step)
        self.assertIn('acceptance-result-missing', preserve_step)
        self.assertIn("Fail if comparison evidence could not be safely uploaded", workflow)
        self.assertIn("steps.cleanup_full_stack.outputs.sanitization_success != 'true'", workflow)

    def test_workflow_diagnostics_and_cleanup_are_limited_to_the_run_owned_stack(self):
        repository = Path(__file__).resolve().parents[2]
        workflow = (repository / ".github" / "workflows" / "dotnet-test.yml").read_text(encoding="utf-8-sig")
        cleanup_start = workflow.index("- name: Collect logs and clean up this run's containers")
        self.assertIn("if: ${{ always() }}", workflow[cleanup_start:])
        cleanup_step = workflow[cleanup_start:]

        self.assertIn('stack_id="gha-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"', workflow)
        self.assertIn("--filter 'label=duck.aspire.owner=duck-apphost'", cleanup_step)
        self.assertIn('--filter "label=duck.aspire.stack=$stack_id"', cleanup_step)
        self.assertIn("from scripts.capture_aspire_dcp_logs import sanitize", cleanup_step)
        self.assertNotIn('docker inspect "$container_id"', cleanup_step)
        self.assertNotIn("docker image ls", cleanup_step)

    def test_workflow_skips_full_stack_artifact_upload_when_sanitization_fails(self):
        repository = Path(__file__).resolve().parents[2]
        workflow = (repository / ".github" / "workflows" / "dotnet-test.yml").read_text(encoding="utf-8-sig")
        cleanup_start = workflow.index("- name: Collect logs and clean up this run's containers")
        upload_start = workflow.index("- name: Upload full-stack acceptance evidence")
        cleanup_step = workflow[cleanup_start:upload_start]
        upload_step = workflow[upload_start:]

        self.assertIn("id: cleanup_full_stack", cleanup_step)
        self.assertIn("scripts/sanitize_aspire_artifacts.py", cleanup_step)
        self.assertIn('echo \"sanitization_success=$sanitization_success\" >> \"$GITHUB_OUTPUT\"', cleanup_step)
        self.assertIn("steps.cleanup_full_stack.outputs.sanitization_success == 'true'", upload_step)
        self.assertIn('echo \"archive_success=$archive_success\" >> \"$GITHUB_OUTPUT\"', cleanup_step)
        self.assertIn("Fail if match archive finalization failed", upload_step)
        self.assertIn("steps.cleanup_full_stack.outputs.archive_success == 'false'", upload_step)

    def test_comparison_mode_probes_owned_trackers_health_and_shared_vision_count_window(self):
        clock = FakeClock()
        observed_paths = []

        def probe(port, _timeout, path="/health/ready"):
            observed_paths.append((port, path))
            return 200

        counts = iter([100, 80, 200, 81])
        with patch("wait_aspire_stack_readiness._read_vision_count", side_effect=lambda *_args: next(counts)):
            result = wait_for_readiness(
                42,
                timeout_seconds=10,
                poll_interval_seconds=1,
                probe=probe,
                is_alive=lambda _pid: True,
                verify_stack=lambda _stack, _comparison: (True, None),
                comparison_health=lambda _port, _timeout: {
                    "status": 200,
                    "body": {"isReady": True, "sources": [{"logicalRole": "TIGERs", "sourceUuid": "tigers-ci"}]},
                },
                stack_id="gha-123-1",
                comparison=True,
                clock=clock,
                sleep=clock.sleep,
            )

        self.assertEqual("ready", result.status)
        self.assertEqual(5.0, clock.now)
        self.assertIn((39107, "/health/comparison"), observed_paths)
        self.assertEqual(200, result.polls[0]["resources"]["tracker-tigers"])
        self.assertEqual(200, result.polls[0]["resources"]["tracker-erforce"])
        self.assertEqual(100, result.comparison_vision_count_window["runtimehost-vision_before"])
        self.assertEqual(200, result.comparison_vision_count_window["runtimehost-vision_after"])
        self.assertEqual(80, result.comparison_vision_count_window["debughost-vision_before"])
        self.assertEqual(81, result.comparison_vision_count_window["debughost-vision_after"])
        final_poll = result.polls[-1]
        self.assertEqual("tigers-ci", final_poll["comparison_health_after"]["body"]["sources"][0]["sourceUuid"])

    def test_comparison_mode_fails_when_either_host_vision_counter_stalls(self):
        counts = iter([100, 200, 101, 200])
        with patch("wait_aspire_stack_readiness._read_vision_count", side_effect=lambda *_args: next(counts)):
            result = wait_for_readiness(
                42,
                probe=lambda _port, _timeout, _path="/health/ready": 200,
                is_alive=lambda _pid: True,
                stack_id="gha-123-1",
                comparison=True,
                clock=FakeClock(),
                sleep=lambda _seconds: None,
            )

        self.assertEqual("failed", result.status)
        self.assertEqual("comparison_vision_count_stalled", result.failure_category)

    def test_comparison_mode_rechecks_apphost_after_vision_count_window(self):
        clock = FakeClock()
        alive_calls = 0
        stack_checks = 0

        def is_alive(_pid):
            nonlocal alive_calls
            alive_calls += 1
            return alive_calls == 1

        def verify_stack(_stack, _comparison):
            nonlocal stack_checks
            stack_checks += 1
            return True, None

        with patch("wait_aspire_stack_readiness._read_vision_count", side_effect=[100, 80, 200, 81]):
            result = wait_for_readiness(
                42,
                timeout_seconds=10,
                probe=lambda _port, _timeout, _path="/health/ready": 200,
                is_alive=is_alive,
                verify_stack=verify_stack,
                stack_id="gha-123-1",
                comparison=True,
                clock=clock,
                sleep=clock.sleep,
            )

        self.assertEqual("failed", result.status)
        self.assertEqual("apphost_exited", result.failure_category)
        self.assertEqual(2, alive_calls)
        self.assertEqual(2, stack_checks)

    def test_comparison_mode_rechecks_resource_health_after_vision_count_window(self):
        clock = FakeClock()
        probe_calls = {}
        stack_checks = 0

        def probe(port, _timeout, path="/health/ready"):
            key = (port, path)
            probe_calls[key] = probe_calls.get(key, 0) + 1
            if key == (39106, "/health/ready") and probe_calls[key] > 1:
                return 503
            return 200

        def verify_stack(_stack, _comparison):
            nonlocal stack_checks
            stack_checks += 1
            return True, None

        with patch("wait_aspire_stack_readiness._read_vision_count", side_effect=[100, 80, 200, 81]):
            result = wait_for_readiness(
                42,
                timeout_seconds=10,
                probe=probe,
                is_alive=lambda _pid: True,
                verify_stack=verify_stack,
                stack_id="gha-123-1",
                comparison=True,
                clock=clock,
                sleep=clock.sleep,
            )

        self.assertEqual("failed", result.status)
        self.assertEqual("comparison_readiness_interrupted", result.failure_category)
        self.assertGreater(probe_calls[(39106, "/health/ready")], 1)
        self.assertEqual(2, stack_checks)

    def test_comparison_mode_rechecks_debughost_health_after_vision_count_window(self):
        clock = FakeClock()
        probe_calls = {}

        def probe(port, _timeout, path="/health/ready"):
            key = (port, path)
            probe_calls[key] = probe_calls.get(key, 0) + 1
            if key == (39107, "/health/comparison") and probe_calls[key] > 1:
                return 503
            return 200

        with patch("wait_aspire_stack_readiness._read_vision_count", side_effect=[100, 80, 200, 81]):
            result = wait_for_readiness(
                42,
                timeout_seconds=10,
                probe=probe,
                is_alive=lambda _pid: True,
                verify_stack=lambda _stack, _comparison: (True, None),
                stack_id="gha-123-1",
                comparison=True,
                clock=clock,
                sleep=clock.sleep,
            )

        self.assertEqual("failed", result.status)
        self.assertEqual("comparison_readiness_interrupted", result.failure_category)
        self.assertGreater(probe_calls[(39107, "/health/comparison")], 1)

    def test_comparison_mode_rechecks_owned_stack_after_vision_count_window(self):
        clock = FakeClock()
        checks = 0

        def verify_stack(_stack, _comparison):
            nonlocal checks
            checks += 1
            return (checks == 1, None if checks == 1 else "tracker-erforce is no longer running")

        with patch("wait_aspire_stack_readiness._read_vision_count", side_effect=[100, 80, 200, 81]):
            result = wait_for_readiness(
                42,
                timeout_seconds=10,
                probe=lambda _port, _timeout, _path="/health/ready": 200,
                is_alive=lambda _pid: True,
                verify_stack=verify_stack,
                stack_id="gha-123-1",
                comparison=True,
                clock=clock,
                sleep=clock.sleep,
            )

        self.assertEqual("failed", result.status)
        self.assertEqual("owned_stack_mismatch", result.failure_category)
        self.assertEqual(2, checks)

    def test_probe_returns_status_without_reading_response_body(self):
        response = MagicMock()
        response.status = 200
        response.__enter__.return_value = response

        with patch("wait_aspire_stack_readiness.urlopen", return_value=response) as urlopen:
            self.assertEqual(200, probe_health(39104, 0.5))

        urlopen.assert_called_once_with("http://127.0.0.1:39104/health/ready", timeout=0.5)
        response.read.assert_not_called()

    def test_probe_preserves_http_failure_code_and_sanitizes_connection_failure(self):
        failure = HTTPError("http://127.0.0.1:39104/health/ready", 503, "Unavailable", None, None)
        with patch("wait_aspire_stack_readiness.urlopen", side_effect=failure):
            self.assertEqual(503, probe_health(39104, 0.5))
        with patch("wait_aspire_stack_readiness.urlopen", side_effect=OSError("private detail")):
            self.assertEqual("unreachable", probe_health(39104, 0.5))

    def test_vision_count_reads_aspnet_camel_case_json_property(self):
        response = MagicMock()
        response.__enter__.return_value = response
        response.read.return_value = b'{"visionPacketsReceived": 123}'

        with patch("wait_aspire_stack_readiness.urlopen", return_value=response):
            self.assertEqual(123, _read_vision_count(39109, 0.5))

    def test_waits_until_every_resource_is_ready_in_the_same_poll_cycle(self):
        clock = FakeClock()
        cycles = [
            {"simulator": 200, "game-controller": 200, "cm4-sim": 503, "crane": 200},
            {"simulator": 200, "game-controller": 200, "cm4-sim": 200, "crane": 200},
        ]
        cycle_index = 0

        def probe(port, _timeout):
            nonlocal cycle_index
            name = {39101: "simulator", 39102: "game-controller", 39103: "cm4-sim", 39104: "crane"}[port]
            result = cycles[cycle_index][name]
            if name == "crane":
                cycle_index += 1
            return result

        result = wait_for_readiness(
            42,
            timeout_seconds=5,
            poll_interval_seconds=1,
            probe=probe,
            is_alive=lambda _pid: True,
            clock=clock,
            sleep=clock.sleep,
        )

        self.assertEqual("ready", result.status)
        self.assertEqual(2, len(result.polls))
        self.assertEqual(1.0, clock.now)

    def test_reports_startup_readiness_timeout_for_missing_wrapper(self):
        clock = FakeClock()

        def probe(port, _timeout):
            return 503 if port == 39104 else 200

        result = wait_for_readiness(
            42,
            timeout_seconds=2,
            poll_interval_seconds=1,
            probe=probe,
            is_alive=lambda _pid: True,
            clock=clock,
            sleep=clock.sleep,
        )

        self.assertEqual("failed", result.status)
        self.assertEqual("wrapper_readiness_timeout", result.failure_category)
        self.assertIn("crane:503", result.reason)
        self.assertEqual(3, len(result.polls))

    def test_fails_as_startup_error_when_apphost_exits(self):
        result = wait_for_readiness(
            42,
            probe=lambda _port, _timeout: "unreachable",
            is_alive=lambda _pid: False,
        )

        self.assertEqual("failed", result.status)
        self.assertEqual("apphost_exited", result.failure_category)
        self.assertEqual(1, len(result.polls))

    def test_stale_health_200_without_this_runs_owned_stack_blocks_readiness(self):
        calls = []

        def docker_run(command, **_kwargs):
            calls.append(command)
            from subprocess import CompletedProcess
            return CompletedProcess(command, 0, "", "")

        stack_valid, reason = verify_owned_stack("gha-123-1", run=docker_run)
        self.assertFalse(stack_valid)
        self.assertIn("simulator", reason)

        result = wait_for_readiness(
            42,
            probe=lambda _port, _timeout: 200,
            is_alive=lambda _pid: True,
            verify_stack=lambda stack: verify_owned_stack(stack, run=docker_run),
            stack_id="gha-123-1",
        )
        self.assertEqual("failed", result.status)
        self.assertEqual("owned_stack_mismatch", result.failure_category)
        self.assertFalse(result.polls[0]["owned_stack_valid"])
        self.assertEqual(2, len(calls))

    def test_current_stack_all_resources_must_be_unique_running_and_host_networked(self):
        inspections = {
            resource: {
                "Name": f"/duck-gha-123-1-{resource}",
                "Config": {"Labels": {
                    "duck.aspire.owner": "duck-apphost",
                    "duck.aspire.stack": "gha-123-1",
                    "duck.aspire.resource": resource,
                    "duck.aspire.run": f"run-{resource}",
                }},
                "State": {"Running": True},
                "HostConfig": {"NetworkMode": "host"},
            }
            for resource in REQUIRED_RESOURCES
        }

        def make_docker_runner(*, duplicate=None, stopped=None, wrong_stack=None):
            def docker_run(command, **_kwargs):
                if command[1] == "ps":
                    resource = command[-1].split("=")[-1]
                    if duplicate == resource:
                        return type("Result", (), {"returncode": 0, "stdout": "id-a\nid-b\n"})()
                    return type("Result", (), {"returncode": 0, "stdout": "id-" + resource + "\n"})()
                resource = command[-1].removeprefix("id-")
                container = inspections[resource]
                if stopped == resource:
                    container["State"]["Running"] = False
                if wrong_stack == resource:
                    container["Config"]["Labels"]["duck.aspire.stack"] = "old-stack"
                return type("Result", (), {"returncode": 0, "stdout": __import__("json").dumps([container])})()
            return docker_run

        # Restore shared fixture mutations between each case.
        import copy
        pristine = copy.deepcopy(inspections)
        valid_runner = make_docker_runner()
        self.assertEqual((True, None), verify_owned_stack("gha-123-1", run=valid_runner))
        valid_result = wait_for_readiness(
            42,
            probe=lambda _port, _timeout: 200,
            is_alive=lambda _pid: True,
            verify_stack=lambda stack: verify_owned_stack(stack, run=valid_runner),
            stack_id="gha-123-1",
        )
        self.assertEqual("ready", valid_result.status)
        self.assertTrue(valid_result.polls[0]["owned_stack_valid"])

        for case in ("duplicate", "stopped", "wrong_stack"):
            inspections.clear()
            inspections.update(copy.deepcopy(pristine))
            kwargs = {case: "cm4-sim"}
            invalid_runner = make_docker_runner(**kwargs)
            accepted, reason = verify_owned_stack("gha-123-1", run=invalid_runner)
            self.assertFalse(accepted)
            self.assertIn("cm4-sim", reason)
            result = wait_for_readiness(
                42,
                probe=lambda _port, _timeout: 200,
                is_alive=lambda _pid: True,
                verify_stack=lambda stack: verify_owned_stack(stack, run=invalid_runner),
                stack_id="gha-123-1",
            )
            self.assertEqual("failed", result.status)
            self.assertEqual("owned_stack_mismatch", result.failure_category)
            self.assertFalse(result.polls[0]["owned_stack_valid"])


if __name__ == "__main__":
    unittest.main()
