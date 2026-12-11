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
        self.assertEqual(out, "BROKER_CPUS=0-5,8-13\nCLIENT_CPUS=6-7,14-15\n")

    def test_adjacent_siblings_stay_together(self):
        code, out, _ = run(topology([(cpu, cpu // 2) for cpu in range(16)]))
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-11\nCLIENT_CPUS=12-15\n")

    def test_runner_without_smt_splits_by_vcpu(self):
        code, out, _ = run(topology([(cpu, cpu) for cpu in range(4)]))
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-1\nCLIENT_CPUS=2-3\n")

    def test_sockets_with_reused_core_ids_are_distinct_cores(self):
        text = HEADER + "0,0,0\n1,1,0\n2,0,1\n3,1,1\n"
        code, out, _ = run(text, "--client-cores", "1")
        self.assertEqual(code, 0)
        self.assertEqual(out, "BROKER_CPUS=0-2\nCLIENT_CPUS=3\n")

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


if __name__ == "__main__":
    unittest.main()
