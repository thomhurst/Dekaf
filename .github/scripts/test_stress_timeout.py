import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from stress_timeout import VALIDATION_WARMUP_SECONDS, budget
from test_fixed_worker_pool import bash_path, workflow_script


def select_lanes(**overrides):
    """Run the workflow's real lane selector and return the selected matrix entries."""
    script = 'python3() { "$TEST_PYTHON" "$@"; }\n' + workflow_script("Select lanes for this run")
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        (root / ".github/scripts").mkdir(parents=True)
        shutil.copyfile(Path(__file__).with_name("stress_timeout.py"), root / ".github/scripts/stress_timeout.py")
        (root / "workflow.sh").write_text(script, encoding="utf-8", newline="\n")
        environment = dict(
            os.environ, EVENT_NAME="workflow_dispatch", LANE="all", FULL_RUN="false",
            GITHUB_REF="refs/heads/main", BASELINE_SHA="", FIXED_WORKER_THREADS="0",
            DISPATCH_SHAPE="cheap", PROFILE_MODE="off", CONSUMER_FETCH_DIAGNOSTICS="false",
            ADAPTIVE_CONNECTIONS="false", ABA_SECOND_CANDIDATE="false", DURATION_MINUTES="15",
            PRODUCER_WARMUP_SECONDS="180", GITHUB_OUTPUT="output.txt",
            TEST_PYTHON=Path(sys.executable).as_posix(),
        )
        environment.update(overrides)
        completed = subprocess.run([bash_path(), "-e", "-o", "pipefail", "workflow.sh"], cwd=root,
                                   env=environment, capture_output=True, encoding="utf-8", timeout=30)
        if completed.returncode != 0:
            raise AssertionError(completed.stdout + completed.stderr)
        outputs = dict(line.split("=", 1) for line in (root / "output.txt").read_text().splitlines())
        return json.loads(outputs["matrix"])["include"], outputs


class StressTimeoutTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("jq"), "jq is required to exercise workflow lane selection")
    def test_workflow_outbox_budget_includes_aba_scaling(self):
        workflow = (Path(__file__).resolve().parents[1] / "workflows/stress-tests.yml").read_text(encoding="utf-8")
        lanes = re.search(r"cat > lanes\.json << 'EOF'\n(?P<body>.*?)\n\s*EOF\n", workflow, re.DOTALL)
        selection = re.search(r"matrix=\$\(jq -c .*? '\n(?P<filter>.*?)' lanes\.json\)", workflow, re.DOTALL)
        self.assertIsNotNone(lanes)
        self.assertIsNotNone(selection)
        for baseline, segments, duration, warmup, expected in (
            ("", 3, 15, 3600, 154),
            ("a" * 40, 3, 15, 900, 171),
            ("a" * 40, 4, 15, 900, 220),
            ("a" * 40, 4, 5, 180, 120),
            ("a" * 40, 4, 15, 999999, None),
        ):
            with self.subTest(baseline=bool(baseline), segments=segments, warmup=warmup):
                selected = subprocess.run(
                    ["jq", "-c", "--arg", "full_run", "false",
                     "--arg", "keyed_shape", "scalar", "--arg", "lane", "outbox-1b", "--arg", "client", "dekaf",
                     "--arg", "shape", "cheap", "--arg", "profile_mode", "off",
                     "--arg", "baseline_sha", baseline, "--argjson", "aba_segments", str(segments),
                     selection.group("filter")],
                    input=lanes.group("body"), encoding="utf-8", capture_output=True, check=True, timeout=30,
                )
                matrix = json.loads(selected.stdout)
                if expected is None:
                    with self.assertRaisesRegex(ValueError, "360-minute"):
                        budget(matrix, duration, warmup)
                else:
                    lane = budget(matrix, duration, warmup)["include"][0]
                    self.assertEqual(expected, lane["timeout_minutes"])
                    self.assertTrue(lane["manual_only"])
                    if baseline:
                        self.assertEqual(segments == 4, lane["aba_second_candidate"])
                    else:
                        self.assertEqual(1, lane["producer_samples"])

    def test_regular_outbox_budgets_both_warmups_without_doubling_result_count(self):
        for paired, expected in ((1, 154), (2, 292)):
            with self.subTest(paired=paired):
                lane = dict(scenario="outbox", client="dekaf", paired_samples=paired, timeout_minutes=120)
                actual = budget({"include": [lane]}, 15, 3600)["include"][0]
                self.assertEqual(expected, actual["timeout_minutes"])
                self.assertEqual(paired, actual["producer_samples"])

    def test_outbox_aba_budgets_two_warmups_for_each_sample_and_both_preflights(self):
        for second_candidate, expected in ((False, 171), (True, 220)):
            with self.subTest(second_candidate=second_candidate):
                lane = dict(scenario="outbox", baseline_sha="a" * 40,
                            aba_second_candidate=second_candidate, timeout_minutes=120)
                actual = budget({"include": [lane]}, 15, 900)["include"][0]
                self.assertEqual(expected, actual["timeout_minutes"])
                self.assertNotIn("producer_samples", actual)

    def test_outbox_preserves_sufficient_existing_budget(self):
        lane = dict(scenario="outbox", baseline_sha="a" * 40, timeout_minutes=120)
        self.assertEqual(120, budget({"include": [lane]}, 5, 180)["include"][0]["timeout_minutes"])

    def test_outbox_rejects_excessive_regular_and_aba_budgets(self):
        for baseline in ("", "a" * 40):
            with self.subTest(baseline=baseline):
                lane = dict(scenario="outbox", client="dekaf", baseline_sha=baseline, timeout_minutes=120)
                with self.assertRaisesRegex(ValueError, "360-minute"):
                    budget({"include": [lane]}, 15, 999999)

    def test_outbox_accepts_hosted_limit_and_rejects_the_next_minute(self):
        for warmup, expected in ((2791, 360), (2792, None)):
            with self.subTest(warmup=warmup):
                lane = dict(scenario="outbox", baseline_sha="a" * 40, timeout_minutes=120)
                if expected is None:
                    with self.assertRaisesRegex(ValueError, "360-minute"):
                        budget({"include": [lane]}, 15, warmup)
                else:
                    self.assertEqual(expected, budget({"include": [lane]}, 15, warmup)["include"][0]["timeout_minutes"])

    @unittest.skipUnless(bash_path() and shutil.which("jq"), "bash and jq are required for lane selection")
    def test_full_run_splits_dekaf_variants_into_their_own_jobs(self):
        selected, outputs = select_lanes(FULL_RUN="true")
        self.assertEqual("true", outputs["prebuilt_harness"])
        variants = {item["lane"]: item for item in selected if item.get("variants_only")}
        paired = {item["lane"]: item for item in selected if not item.get("variants_only")}
        split = {"producer-1b", "producer-3b", "producer-idempotent-1b", "producer-idempotent-3b"}
        self.assertEqual(split, set(variants))
        self.assertEqual(12, len(paired))
        for lane in split:
            with self.subTest(lane=lane):
                main, extra = paired[lane], variants[lane]
                # The paired job keeps only the order-balanced Dekaf/Confluent samples.
                self.assertEqual(("all", 2, False, False, ""), (
                    main["client"], main["paired_samples"], main["run_3conn"],
                    main["run_adaptive"], main["artifact_suffix"]))
                self.assertEqual(4, main["producer_samples"])
                self.assertNotIn("lane_job", main)
                self.assertEqual(("dekaf", True, True, "variants", "-variants"), (
                    extra["client"], extra["run_3conn"], extra["run_adaptive"],
                    extra["lane_job"], extra["artifact_suffix"]))
                # 3conn, adaptive and the same-VM Confluent control.
                self.assertEqual(3, extra["producer_samples"])
                self.assertLess(extra["timeout_minutes"], main["timeout_minutes"])
        # #5045: the 3-broker producer lanes and consumer-1b balance client order too.
        for lane in ("producer-3b", "producer-idempotent-3b", "producer-acks-all-3b", "consumer-1b"):
            with self.subTest(lane=lane):
                self.assertEqual(2, paired[lane]["paired_samples"])
                self.assertEqual(4, paired[lane]["producer_samples"])
                self.assertGreaterEqual(paired[lane]["timeout_minutes"], 4 * (15 + 3 + 3.5) + 15)
        names = [item["name"] for item in selected]
        self.assertEqual(len(names), len(set(names)))
        artifacts = [f'{item["scenario"]}-{item["brokers"]}{item.get("artifact_suffix", "")}' for item in selected]
        self.assertEqual(len(artifacts), len(set(artifacts)))

    @unittest.skipUnless(bash_path() and shutil.which("jq"), "bash and jq are required for lane selection")
    def test_manual_dispatches_keep_variants_on_the_lane_vm(self):
        for shape, control, adaptive in (("cheap-with-3conn", True, False), ("lane-default", True, True)):
            with self.subTest(shape=shape):
                selected, outputs = select_lanes(LANE="producer-3b", DISPATCH_SHAPE=shape)
                self.assertEqual("true", outputs["prebuilt_harness"])
                self.assertEqual(1, len(selected))
                self.assertEqual((control, adaptive), (selected[0]["run_3conn"], selected[0]["run_adaptive"]))
                self.assertNotIn("variants_only", selected[0])
        selected, outputs = select_lanes(LANE="producer-3b", BASELINE_SHA="a" * 40)
        self.assertEqual("false", outputs["prebuilt_harness"])
        self.assertNotIn("variants_only", selected[0])

    def test_variants_job_budgets_only_its_own_passes(self):
        lane = dict(scenario="producer", client="dekaf", paired_samples=1, variants_only=True,
                    run_3conn=True, run_adaptive=True, timeout_minutes=60)
        actual = budget({"include": [lane]}, 15, 180)["include"][0]
        # 3conn, adaptive and the same-VM Confluent control.
        self.assertEqual(3, actual["producer_samples"])
        self.assertEqual(80, actual["timeout_minutes"])

    def test_workflow_builds_harness_once_and_variants_skip_paired_samples(self):
        workflow = (Path(__file__).resolve().parents[1] / "workflows/stress-tests.yml").read_text(encoding="utf-8")
        build = workflow.split("  build-harness:\n", 1)[1].split("\n  stress-test:\n", 1)[0]
        self.assertIn("runs-on: ubuntu-latest", build)
        self.assertIn("if: needs.select-lanes.outputs.prebuilt_harness == 'true'", build)
        self.assertIn("tar -czf stress-harness.tar.gz tools/Dekaf.StressTests/bin tools/Dekaf.StressTests/obj", build)
        stress = workflow.split("\n  stress-test:\n", 1)[1].split("\n  generate-summary:\n", 1)[0]
        self.assertIn("needs: [select-lanes, build-harness]", stress)
        self.assertIn("needs.build-harness.result == 'skipped'", stress)
        candidate = stress.split("      - name: Build Stress Tests (candidate)\n", 1)[1].split("      - name:", 1)[0]
        self.assertIn("if: matrix.baseline_sha != ''", candidate)
        self.assertIn("STRESS_LANE_JOB: ${{ matrix.lane_job }}", stress)
        self.assertIn('if [ "${{ matrix.variants_only }}" = "true" ]; then', stress)
        self.assertIn("for (( sample = 1; sample <= paired_samples; sample++ )); do", stress)

    def test_workflow_outbox_lane_enables_regular_runtime_validation(self):
        workflow = (Path(__file__).resolve().parents[1] / "workflows/stress-tests.yml").read_text(encoding="utf-8")
        heredoc = re.search(r"cat > lanes\.json << 'EOF'\n(?P<body>.*?)\n\s*EOF\n", workflow, re.DOTALL)
        self.assertIsNotNone(heredoc)
        lane = next(lane for lane in json.loads(heredoc.group("body")) if lane["lane"] == "outbox-1b")
        self.assertEqual("dekaf", lane["client"])
        self.assertTrue(lane["manual_only"])
        actual = budget({"include": [lane]}, 15, 180)["include"][0]
        self.assertEqual(1, actual["producer_samples"])
        step = workflow.split("      - name: Validate regular workload warmup and runtime coverage\n", 1)[1]
        step = step.split("      - name:", 1)[0]
        self.assertIn("if: always() && matrix.baseline_sha == '' && matrix.producer_samples > 0", step)
        self.assertIn("python3 .github/scripts/stress_warmup.py", step)
        self.assertIn('--expected-results "${{ matrix.producer_samples }}"', step)

    def test_regular_producers_budget_every_selected_sample(self):
        for client, paired, control, adaptive, count in (
            ("dekaf", 1, False, False, 1),
            ("dekaf", 1, True, False, 2),
            ("dekaf", 1, True, True, 3),
            ("all", 2, True, True, 6),
            ("all", 2, False, False, 4),
        ):
            with self.subTest(client=client, paired=paired, control=control, adaptive=adaptive):
                lane = dict(scenario="producer", client=client, paired_samples=paired,
                            run_3conn=control, run_adaptive=adaptive, timeout_minutes=30)
                actual = budget({"include": [lane]}, 30, 180)["include"][0]
                self.assertGreaterEqual(actual["timeout_minutes"], count * 36.5 + 15)
                self.assertEqual(count, actual["producer_samples"])

    def test_adaptive_override_does_not_expect_skipped_variant(self):
        lane = dict(scenario="producer-idempotent", client="dekaf", run_adaptive=True, timeout_minutes=30)
        actual = budget({"include": [lane]}, 30, 180, adaptive_connections=True)["include"][0]
        self.assertEqual(1, actual["producer_samples"])
        self.assertEqual(52, actual["timeout_minutes"])

    def test_other_scenarios_keep_their_own_budget(self):
        for scenario in ("producer-transactional", "producer-roundtrip-steady"):
            lane = dict(scenario=scenario, timeout_minutes=90)
            expected = lane.copy()
            self.assertEqual(expected, budget({"include": [lane]}, 30, 180)["include"][0])

    def test_consumer_samples_include_declared_warmup(self):
        for scenario, client, paired, count in (
            ("consumer", "all", 2, 4), ("consumer-batch", "dekaf", 1, 1),
            ("consumer-raw", "dekaf", 1, 1), ("consumer-raw-batch", "dekaf", 1, 1),
            ("hosted-share", "dekaf", 1, 1),
        ):
            with self.subTest(scenario=scenario):
                lane = dict(scenario=scenario, client=client, paired_samples=paired, timeout_minutes=60)
                actual = budget({"include": [lane]}, 15, 3600)["include"][0]
                self.assertGreaterEqual(actual["timeout_minutes"], count * 78.5 + 15)
                self.assertEqual(count, actual["producer_samples"])
        with self.assertRaisesRegex(ValueError, "360-minute"):
            budget({"include": [dict(scenario="consumer", client="all", timeout_minutes=90)]}, 15, 999999)

    def test_regular_producer_cannot_exceed_hosted_limit(self):
        lane = dict(scenario="producer", client="all", paired_samples=2, timeout_minutes=180)
        with self.assertRaisesRegex(ValueError, "360-minute"):
            budget({"include": [lane]}, 30, 999999)

    def test_aba_preflights_use_minimum_warmup_independent_of_requested_warmup(self):
        # 3 x (30 + 3 + 3.5) measured, 2 x (1 + 1/3 + 3.5) preflight, 15 setup.
        matrix = {"include": [{"baseline_sha": "a" * 40, "timeout_minutes": 1}]}
        self.assertEqual(135, budget(matrix, 30, 180)["include"][0]["timeout_minutes"])
        matrix = {"include": [{"baseline_sha": "a" * 40, "timeout_minutes": 1}]}
        self.assertEqual(165, budget(matrix, 30, 780)["include"][0]["timeout_minutes"])

    def test_workflow_preflights_pass_the_budgeted_validation_warmup(self):
        workflow = (Path(__file__).resolve().parents[1] / "workflows/stress-tests.yml").read_text(encoding="utf-8")
        for label in ("validation-a", "validation-b"):
            with self.subTest(label=label):
                call = re.search(rf"run_aba {label} \\\n.*?\n(?P<last>.*?)\n", workflow, re.DOTALL)
                self.assertIsNotNone(call)
                self.assertTrue(call.group("last").rstrip().endswith(
                    f'" 1 --producer-warmup-seconds {VALIDATION_WARMUP_SECONDS}'), call.group("last"))
        self.assertIn('"${segment_warmup[@]}"', workflow)

    def test_workflow_defaults_are_five_minutes_and_sixty_second_warmup(self):
        workflow = (Path(__file__).resolve().parents[1] / "workflows/stress-tests.yml").read_text(encoding="utf-8")
        self.assertRegex(workflow, r"duration_minutes:\n(?:\s+\w+: .*\n)*?\s+default: '5'\n")
        self.assertRegex(workflow, r"producer_warmup_seconds:\n(?:\s+\w+: .*\n)*?\s+default: '60'\n")
        self.assertNotRegex(workflow, r"duration_minutes \|\| '(?!5')")
        self.assertNotRegex(workflow, r"producer_warmup_seconds \|\| '(?!60')")
        self.assertIn('--duration-minutes "${DURATION_MINUTES:-5}"', workflow)
        self.assertIn('--warmup-seconds "${PRODUCER_WARMUP_SECONDS:-60}"', workflow)

    def test_thirty_minute_aba_includes_warmup_validation_and_drain(self):
        matrix = {"include": [{"baseline_sha": "a" * 40, "timeout_minutes": 90}]}
        self.assertEqual(135, budget(matrix, 30, 180)["include"][0]["timeout_minutes"])

    def test_second_candidate_has_its_own_warmup_and_drain_budget(self):
        matrix = {"include": [{"baseline_sha": "a" * 40, "aba_second_candidate": True, "timeout_minutes": 120}]}
        self.assertEqual(171, budget(matrix, 30, 180)["include"][0]["timeout_minutes"])

    def test_requested_duration_and_warmup_scale_budget(self):
        matrix = {"include": [{"baseline_sha": "a" * 40, "timeout_minutes": 90}]}
        self.assertEqual(156, budget(matrix, 30, 600)["include"][0]["timeout_minutes"])

    def test_existing_larger_budget_is_preserved(self):
        matrix = {"include": [{"baseline_sha": "a" * 40, "timeout_minutes": 180}]}
        self.assertEqual(180, budget(matrix, 30, 180)["include"][0]["timeout_minutes"])

    def test_existing_scheduled_budget_is_preserved_when_sufficient(self):
        lane = dict(scenario="producer", client="all", paired_samples=2,
                    run_3conn=True, run_adaptive=True, timeout_minutes=180)
        actual = budget({"include": [lane]}, 15, 180)["include"][0]
        self.assertEqual(180, actual["timeout_minutes"])
        self.assertEqual(6, actual["producer_samples"])

    def test_impossible_hosted_job_is_rejected(self):
        for duration, warmup in ((120, 180), (30, 999999)):
            with self.subTest(duration=duration, warmup=warmup):
                with self.assertRaisesRegex(ValueError, "360-minute"):
                    budget({"include": [{"baseline_sha": "a" * 40, "timeout_minutes": 90}]}, duration, warmup)

    def test_invalid_duration_or_warmup_is_rejected(self):
        for duration, warmup in ((0, 180), (-1, 180), (float("nan"), 180), (float("inf"), 180), (30, 19)):
            with self.subTest(duration=duration, warmup=warmup):
                with self.assertRaises(ValueError):
                    budget({"include": [{"baseline_sha": "a" * 40, "timeout_minutes": 90}]}, duration, warmup)
