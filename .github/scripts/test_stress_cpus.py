import io
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock

import stress_cpus

WORKFLOW = Path(__file__).resolve().parents[1] / "workflows" / "stress-tests.yml"

HEADER = "# The following is the parsable format\n# CPU,Core,Socket\n"


def topology(pairs):
    return HEADER + "".join(f"{cpu},{core},0\n" for cpu, core in pairs)


def run(text, *args):
    stdout, stderr = io.StringIO(), io.StringIO()
    with mock.patch("sys.stdin", io.StringIO(text)), redirect_stdout(stdout), redirect_stderr(stderr):
        code = stress_cpus.main(list(args))
    return code, stdout.getvalue(), stderr.getvalue()


class StressCpuSplitTests(unittest.TestCase):
    def test_siblings_numbered_after_all_cores_stay_together(self):
        # Common x86 layout: cpu N and N+8 are SMT siblings of core N.
        code, out, _ = run(topology([(cpu, cpu % 8) for cpu in range(16)]))
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-5,8-13\nCLIENT_CPUS=6-7,14-15\nIDLE_CPUS=\n")

    def test_adjacent_siblings_stay_together(self):
        code, out, _ = run(topology([(cpu, cpu // 2) for cpu in range(16)]))
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-11\nCLIENT_CPUS=12-15\nIDLE_CPUS=\n")

    def test_runner_without_smt_splits_by_vcpu(self):
        code, out, _ = run(topology([(cpu, cpu) for cpu in range(4)]))
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-1\nCLIENT_CPUS=2-3\nIDLE_CPUS=\n")

    def test_sockets_with_reused_core_ids_are_distinct_cores(self):
        text = HEADER + "0,0,0\n1,1,0\n2,0,1\n3,1,1\n"
        code, out, _ = run(text, "--client-cores", "1")
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-2\nCLIENT_CPUS=3\nIDLE_CPUS=\n")

    def test_one_thread_per_client_core_leaves_the_siblings_idle(self):
        code, out, _ = run(topology([(cpu, cpu % 8) for cpu in range(16)]),
                           "--client-cores", "4", "--client-threads-per-core", "1")
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-3,8-11\nCLIENT_CPUS=4-7\nIDLE_CPUS=12-15\n")

    def test_one_thread_per_client_core_with_adjacent_siblings(self):
        code, out, _ = run(topology([(cpu, cpu // 2) for cpu in range(16)]),
                           "--client-cores", "4", "--client-threads-per-core", "1")
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-7\nCLIENT_CPUS=8,10,12,14\nIDLE_CPUS=9,11,13,15\n")

    def test_rejects_zero_threads_per_core(self):
        code, _, err = run(topology([(cpu, cpu % 8) for cpu in range(16)]), "--client-threads-per-core", "0")
        self.assertEqual(code, 1)
        self.assertIn("thread per core", err)

    def test_fails_when_brokers_would_get_fewer_than_two_cores(self):
        code, out, err = run(topology([(cpu, cpu // 2) for cpu in range(6)]))
        self.assertEqual(code, 1)
        self.assertEqual(out, "")
        self.assertIn("::error::", err)

    def test_fails_on_missing_core_column(self):
        code, _, err = run(HEADER + "0,,0\n1,,0\n")
        self.assertEqual(code, 1)
        self.assertIn("unparseable", err)

    def test_fails_on_empty_topology(self):
        code, _, err = run(HEADER)
        self.assertEqual(code, 1)
        self.assertIn("no CPUs", err)


class StressCpuWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow = WORKFLOW.read_text(encoding="utf-8")

    def test_every_stress_lane_runs_on_the_16_vcpu_runner(self):
        self.assertIn("runs-on: ubicloud-standard-16", self.workflow)
        self.assertNotIn("ubicloud-standard-8", self.workflow)

    def test_cpu_sets_come_from_the_verified_topology(self):
        self.assertIn("lscpu -e", self.workflow)
        self.assertIn("lscpu -p=CPU,CORE,SOCKET | python3 .github/scripts/stress_cpus.py", self.workflow)
        self.assertNotIn("BROKER_CPUS: ${{", self.workflow)
        self.assertNotIn("CLIENT_CPUS: ${{", self.workflow)

    def test_single_broker_uses_host_networking(self):
        self.assertIn("--network host", self.workflow)
        self.assertNotIn("-p 9092:9092", self.workflow)

    def test_client_runs_one_thread_per_core_with_idle_siblings(self):
        self.assertIn("stress_cpus.py --client-cores 4 --client-threads-per-core 1", self.workflow)

    def test_docker_daemons_are_pinned_to_broker_cores(self):
        self.assertIn("pgrep -x 'dockerd|containerd'", self.workflow)
        self.assertIn('taskset -a -p -c "$BROKER_CPUS"', self.workflow)

    def test_testcontainers_brokers_use_host_networking(self):
        self.assertIn("STRESS_BROKER_HOST_NETWORK: 'true'", self.workflow)

    def test_every_broker_loads_the_shared_retention_file(self):
        self.assertIn("--env-file tools/Dekaf.StressTests/Infrastructure/broker-retention.env", self.workflow)
        self.assertNotRegex(self.workflow, r"-e KAFKA_(LOG_RETENTION|LOG_SEGMENT|LOG_CLEANUP|LOG_INITIAL|REPLICA_LAG)")
        retention = (WORKFLOW.parents[2] / "tools/Dekaf.StressTests/Infrastructure/broker-retention.env").read_text()
        settings = [line for line in retention.splitlines() if line and not line.startswith("#")]
        self.assertTrue(settings)
        self.assertTrue(all(line.startswith("KAFKA_") and "=" in line and '"' not in line for line in settings))

    def test_paired_samples_run_without_dekaf_only_diagnostics(self):
        paired = self.workflow.split("STRESS_ARGS=(", 1)[1].split(")", 1)[0]
        self.assertNotIn("--producer-delivery-diagnostics", paired)

    def test_dekaf_only_outbox_and_profiling_runs_keep_delivery_diagnostics(self):
        # OutboxStressTest rejects a run without --producer-delivery-diagnostics, and a
        # manual Dekaf-only dispatch keeps the batch dump for message-loss failures.
        self.assertIn(
            'if [ "$PROFILE_MODE" != "off" ] || [ "${{ matrix.client }}" = "dekaf" ] '
            '|| [ "${{ matrix.scenario }}" = "outbox" ]; then\n'
            '              STRESS_ARGS+=(--producer-delivery-diagnostics)',
            self.workflow)

    def test_variants_job_measures_its_own_confluent_control(self):
        control = self.workflow.split("Running Confluent same-VM control for the variants", 1)[1]
        control = control.split("fi\n", 1)[0]
        self.assertIn("--client confluent", control)
        self.assertIn("--connections-per-broker 1", control)


if __name__ == "__main__":
    unittest.main()
