import io
import json
import os
import subprocess
import sys
import tempfile
import textwrap
import time
import unittest
from contextlib import redirect_stdout
from pathlib import Path

import mutation_report


def report_with(*mutants):
    return {
        "files": {
            "src/Dekaf/Protocol/KafkaProtocolReader.cs": {
                "mutants": list(mutants),
            }
        }
    }


def mutant(status, line, *, name="logical", replacement="false"):
    return {
        "id": str(line),
        "mutatorName": name,
        "replacement": replacement,
        "status": status,
        "location": {
            "start": {"line": line, "column": 1},
            "end": {"line": line, "column": 2},
        },
    }


class MutationReportTests(unittest.TestCase):
    def test_summarize_counts_scored_mutants_and_prioritizes_backlog(self):
        report = report_with(
            mutant("Killed", 10),
            mutant("Timeout", 11),
            mutant("Survived", 30, name="equality", replacement="!= target"),
            mutant("NoCoverage", 20, name="boolean", replacement="true"),
            mutant("Ignored", 40),
            mutant("CompileError", 41),
            mutant("RuntimeError", 42),
        )

        summary = mutation_report.summarize(report)

        self.assertEqual(50.0, summary.score)
        self.assertEqual(2, summary.detected)
        self.assertEqual(2, summary.undetected)
        self.assertEqual(1, summary.statuses["Survived"])
        self.assertEqual(1, summary.statuses["NoCoverage"])
        self.assertEqual(
            ["Survived", "NoCoverage"],
            [entry.status for entry in summary.backlog],
        )
        self.assertEqual(30, summary.backlog[0].line)

    def test_render_reports_delta_and_flags_only_large_drop(self):
        previous = mutation_report.summarize(
            report_with(
                *[mutant("Killed", line) for line in range(1, 10)],
                mutant("Survived", 20),
            )
        )
        current = mutation_report.summarize(
            report_with(
                *[mutant("Killed", line) for line in range(1, 8)],
                *[mutant("Survived", line) for line in range(20, 23)],
            )
        )

        markdown, failed = mutation_report.render_markdown(current, previous, max_drop=5.0)

        self.assertTrue(failed)
        self.assertIn("70.00%", markdown)
        self.assertIn("-20.00 percentage points", markdown)
        self.assertIn("large-drop gate: failed", markdown.lower())

        _, small_drop_failed = mutation_report.render_markdown(previous, previous, max_drop=5.0)
        self.assertFalse(small_drop_failed)

    def test_render_without_baseline_passes_and_explains_first_run(self):
        current = mutation_report.summarize(report_with(mutant("Killed", 1)))

        markdown, failed = mutation_report.render_markdown(current, None, max_drop=5.0)

        self.assertFalse(failed)
        self.assertIn("Previous score: unavailable (first retained run)", markdown)
        self.assertIn("Large-drop gate: passed (no baseline)", markdown)

    def test_report_without_files_is_rejected(self):
        with self.assertRaisesRegex(ValueError, "no 'files' object"):
            mutation_report.summarize({})

    def test_pending_mutants_are_reported_but_not_scored(self):
        summary = mutation_report.summarize(
            report_with(mutant("Killed", 1), mutant("Survived", 2), mutant("Pending", 3))
        )

        markdown, failed = mutation_report.render_markdown(summary, None, max_drop=5)

        self.assertEqual(50.0, summary.score)
        self.assertIn("| Pending | 1 |", markdown)
        self.assertFalse(failed)

    def test_incomplete_run_is_reported_as_partial_and_not_gated(self):
        current = mutation_report.summarize(
            report_with(mutant("Killed", 1), mutant("Survived", 2), mutant("Pending", 3))
        )
        previous = mutation_report.summarize(report_with(mutant("Killed", 1), mutant("Killed", 2)))

        markdown, failed = mutation_report.render_markdown(current, previous, max_drop=5, incomplete=True)

        self.assertFalse(failed)
        self.assertIn("- Run: **incomplete** (pending mutants: 1;", markdown)
        self.assertIn("- Large-drop gate: skipped (incomplete run)", markdown)
        self.assertNotIn("first retained run", markdown)
        self.assertNotIn("Previous score", markdown)

    def test_cli_ignores_previous_report_for_incomplete_run(self):
        current = report_with(mutant("Killed", 1), mutant("Survived", 2), mutant("Pending", 3))
        previous = report_with(mutant("Killed", 1), mutant("Killed", 2))

        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            current_path = root / "current.json"
            previous_path = root / "previous.json"
            summary_path = root / "summary.md"
            current_path.write_text(json.dumps(current), encoding="utf-8")
            previous_path.write_text(json.dumps(previous), encoding="utf-8")

            exit_code = mutation_report.main(
                [
                    str(current_path),
                    "--previous",
                    str(previous_path),
                    "--incomplete",
                    "--summary",
                    str(summary_path),
                ]
            )

            self.assertEqual(0, exit_code)
            self.assertIn("skipped (incomplete run)", summary_path.read_text(encoding="utf-8"))

    def test_non_positive_max_drop_is_rejected(self):
        current = mutation_report.summarize(report_with(mutant("Killed", 1)))

        with self.assertRaisesRegex(ValueError, "greater than zero"):
            mutation_report.render_markdown(current, None, max_drop=0)

    def test_workflow_only_appends_summary_when_reporter_created_it(self):
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")

        self.assertIn('if [ -f artifacts/mutation-summary.md ]; then', workflow)
        self.assertIn('cat artifacts/mutation-summary.md >> "$GITHUB_STEP_SUMMARY"', workflow)

    def test_workflow_finds_only_successful_campaign_baselines(self):
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")

        self.assertIn("ARTIFACT_NAME: mutato-baseline-${{ matrix.campaign }}", workflow)
        self.assertIn("actions/artifacts?name=${ARTIFACT_NAME}", workflow)
        self.assertIn(
            "- name: Upload successful mutation baseline\n"
            "        if: success() && steps.mutato.outputs.complete == 'true'\n",
            workflow,
        )
        self.assertIn("name: mutato-baseline-${{ matrix.campaign }}", workflow)
        self.assertIn("name: mutation-results-${{ matrix.campaign }}", workflow)

    def test_workflow_neither_gates_nor_keeps_partial_runs(self):
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")
        run_step = workflow.split("- name: Run mutation tests", 1)[1]
        run_step = run_step.split("- name: Save Mutato run history", 1)[0]
        gate_step = workflow.split("- name: Report trend and enforce large-drop gate", 1)[1]
        gate_step = gate_step.split("- name: Upload successful mutation baseline", 1)[0]

        # Only a clean exit counts as complete; a budget stop is partial, anything else fails.
        self.assertIn('0)\n              echo "complete=true"', run_step)
        self.assertIn('124|130)', run_step)
        self.assertIn('echo "complete=false"', run_step.split("124|130)", 1)[1])
        self.assertIn('exit "$status"', run_step)
        # A partial run is reported as partial and never compared with the previous baseline.
        self.assertIn("COMPLETE: ${{ steps.mutato.outputs.complete }}", gate_step)
        self.assertIn(
            'if [ "$COMPLETE" != "true" ]; then\n'
            "            args+=(--incomplete)\n"
            '          elif [ -n "$previous_report" ]; then\n'
            '            args+=(--previous "$previous_report")\n',
            gate_step,
        )
        self.assertEqual(1, gate_step.count("--previous"))

    def test_workflow_carries_run_history_between_runs_as_an_artifact(self):
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")
        before_run, after_run = workflow.split("- name: Run mutation tests", 1)
        save_step = after_run.split("- name: Save Mutato run history", 1)[1]
        save_step = save_step.split("- name: Report trend", 1)[0]

        # The repository's caches exceed GitHub's limit, so a cache doesn't last a week.
        self.assertNotIn("actions/cache", workflow)
        self.assertIn("ARTIFACT_NAME: mutato-history-${{ matrix.campaign }}", before_run)
        self.assertIn("run-id: ${{ steps.previous-history.outputs.run_id }}", before_run)
        self.assertIn("if: always() && steps.mutato.outcome != 'skipped'", save_step)
        # A re-run attempt keeps the run id; its history must replace the first attempt's.
        self.assertIn("overwrite: true", save_step)
        for step in (before_run, save_step):
            self.assertIn("name: mutato-history-${{ matrix.campaign }}", step)
            self.assertIn("path: ${{ runner.temp }}/mutato-cache/history", step)

    def test_workflow_asks_for_reuse_when_the_mutato_version_needs_it(self):
        root = Path(__file__).parents[2]
        workflow = (root / ".github/workflows/mutation-tests.yml").read_text(encoding="utf-8")
        tools = json.loads((root / ".config/dotnet-tools.json").read_text(encoding="utf-8"))["tools"]
        version = tuple(int(part) for part in tools["dotnet-mutato"]["version"].split("-")[0].split("."))
        run_step = workflow.split("- name: Run mutation tests", 1)[1]

        # Mutato 0.9.10 made reuse opt-in; without it a budget-stopped campaign starts over every week.
        if version >= (0, 9, 10):
            self.assertIn("'--no-reuse' || '--reuse'", run_step)

    def run_mutation_step(self, mutato, budget_minutes):
        """Run the workflow's own script with a stand-in for `dotnet`; return (exit code, outputs, files it wrote)."""
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")
        script = workflow.split("- name: Run mutation tests", 1)[1]
        script = script.split("        run: |\n", 1)[1].split("\n\n      # Skipped when", 1)[0]
        script = textwrap.dedent(script)
        script = script.replace("${{ matrix.campaign }}", "test").replace("${{ matrix.args }}", "")
        self.assertNotIn("${{", script)

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            # Like `dotnet tool run`, the wrapper outlives SIGINT and returns its child's exit code.
            (root / "dotnet").write_text(
                "#!/usr/bin/env bash\ntrap : INT\nmutato &\nchild=$!\n"
                "while :; do wait $child; status=$?; kill -0 $child 2>/dev/null || exit $status; done\n",
                encoding="utf-8",
            )
            (root / "mutato").write_text("#!/usr/bin/env python3\n" + textwrap.dedent(mutato), encoding="utf-8")
            (root / "dotnet").chmod(0o755)
            (root / "mutato").chmod(0o755)
            result = subprocess.run(
                ["bash", "-e", "-c", script],
                cwd=root,
                env={
                    **os.environ,
                    "PATH": f"{root}{os.pathsep}{os.environ['PATH']}",
                    "GITHUB_OUTPUT": str(root / "output"),
                    "BUDGET_MINUTES": budget_minutes,
                    "NO_REUSE": "",
                },
                capture_output=True,
                text=True,
                timeout=60,
            )
            files = {path.name: path.read_text(encoding="utf-8") for path in root.iterdir()}
            return result.returncode, files.get("output", ""), files

    @unittest.skipUnless(sys.platform == "linux", "runs the workflow script with the runner's timeout")
    def test_budget_stop_lets_mutato_save_its_history(self):
        mutato = """
            import pathlib, signal, sys, time

            def stop(*_):
                signal.signal(signal.SIGINT, signal.SIG_IGN)
                time.sleep(1)  # finishing in-flight mutants
                pathlib.Path("history").touch()
                sys.exit(130)

            signal.signal(signal.SIGINT, stop)
            pathlib.Path("ready").write_text(str(time.monotonic()))
            time.sleep(30)
            """
        budget_seconds = 1.2
        while True:
            started = time.monotonic()
            exit_code, outputs, files = self.run_mutation_step(mutato, budget_minutes=str(budget_seconds / 60))
            # The budget starts after `started`, so a stand-in that was ready within it got the signal.
            # On a slower runner the signal can come too early, which says nothing: allow more time.
            # The step's 60-second limit ends the loop.
            if "ready" in files and float(files["ready"]) - started < budget_seconds:
                break
            budget_seconds *= 4

        self.assertEqual((0, "complete=false\n", True), (exit_code, outputs, "history" in files))

    @unittest.skipUnless(sys.platform == "linux", "runs the workflow script with the runner's timeout")
    def test_killed_run_fails_the_step(self):
        # 137 is also the code of a process killed for running out of memory.
        exit_code, outputs, _ = self.run_mutation_step("raise SystemExit(137)", budget_minutes="1")

        self.assertEqual((137, ""), (exit_code, outputs))

    def test_workflow_builds_compatibility_fixture_before_mutato(self):
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")
        before_run = workflow.split("- name: Run mutation tests", 1)[0]

        # Mutato's own build can't produce the bin/Release copy Dekaf.Benchmarks needs.
        self.assertIn(
            "dotnet build src/Dekaf/Dekaf.csproj --configuration Release --framework netstandard2.0",
            before_run,
        )

    def test_workflow_caps_mutation_host_heaps(self):
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")
        run_step = workflow.split("- name: Run mutation tests", 1)[1]
        run_step = run_step.split("run: |", 1)[0]

        # An allocating mutant must fail its own worker, not exhaust the runner.
        self.assertIn("DOTNET_GCHeapHardLimit: '0xC0000000'", run_step)

    def test_workflow_fails_closed_when_baseline_download_fails(self):
        workflow_path = Path(__file__).parents[1] / "workflows" / "mutation-tests.yml"
        workflow = workflow_path.read_text(encoding="utf-8")
        download_step = workflow.split("- name: Download previous mutation result", 1)[1]
        download_step = download_step.split("- name: Run mutation tests", 1)[0]

        self.assertNotIn("continue-on-error", download_step)

    def test_cli_writes_summary_and_returns_failure_for_large_drop(self):
        current = report_with(mutant("Killed", 1), mutant("Survived", 2))
        previous = report_with(mutant("Killed", 1), mutant("Killed", 2))

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            current_path = root / "current.json"
            previous_path = root / "previous.json"
            summary_path = root / "summary.md"
            current_path.write_text(json.dumps(current), encoding="utf-8")
            previous_path.write_text(json.dumps(previous), encoding="utf-8")

            stdout = io.StringIO()
            with redirect_stdout(stdout):
                exit_code = mutation_report.main(
                    [
                        str(current_path),
                        "--previous",
                        str(previous_path),
                        "--max-drop",
                        "5",
                        "--summary",
                        str(summary_path),
                    ]
                )

            self.assertEqual(1, exit_code)
            self.assertIn(
                "large-drop gate: failed",
                summary_path.read_text(encoding="utf-8").lower(),
            )
            self.assertIn("::error::", stdout.getvalue())


if __name__ == "__main__":
    unittest.main()
