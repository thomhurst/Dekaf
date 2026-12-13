import json
import re
import tempfile
import unittest
from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path

from stress_trend import (
    HISTORY_LIMIT,
    _identity,
    _pair_identity,
    emit_annotations,
    evaluate_and_update,
    format_markdown,
    main,
)


def stress_workflow_text():
    return (
        Path(__file__).parent.parent / "workflows" / "stress-tests.yml"
    ).read_text(encoding="utf-8")


def result(messages_per_second=1000.0, cpu_micros_per_message=2.0, **overrides):
    value = {
        "scenario": "producer",
        "client": "Dekaf",
        "brokerCount": 1,
        "durationMinutes": 15,
        "messageSizeBytes": 1000,
        "effectiveMessagesPerSecond": messages_per_second,
        "cpuMicrosPerMessage": cpu_micros_per_message,
        "throughput": {},
    }
    value.update(overrides)
    return value


def history_run(index, messages_per_second=1000.0, cpu_micros_per_message=2.0, **trends):
    observation = {
        "scenario": "producer",
        "client": "Dekaf",
        "brokerCount": 1,
        "durationMinutes": 15,
        "messageSizeBytes": 1000,
        "messagesPerSecond": messages_per_second,
        "cpuMicrosPerMessage": cpu_micros_per_message,
    }
    observation.update(trends)
    return {
        "runStartedAtUtc": f"2026-06-{index:02d}T02:00:00Z",
        "results": [observation],
    }


def paired_history_run(
    index,
    dekaf_messages_per_second=1000.0,
    confluent_messages_per_second=500.0,
    **trends,
):
    run = history_run(index, dekaf_messages_per_second, **trends)
    # Trend overrides describe the Dekaf observation only; copying a regression
    # trend onto the control would mark the lane environment-shifted.
    confluent = {
        **{
            key: value
            for key, value in run["results"][0].items()
            if not key.endswith("Trend")
        },
        "client": "Confluent",
        "messagesPerSecond": confluent_messages_per_second,
    }
    run["results"].append(confluent)
    return run


def intra_run_result(
    client="Dekaf",
    steady_ratio=0.6,
    slope=-8.0,
    messages_per_second=1000.0,
    **overrides,
):
    value = result(
        client=client,
        messages_per_second=messages_per_second,
        steadyStatePeakRatio=steady_ratio,
        intraRunDriftPercent=-35.9,
        throughputSlopePercentPerMinute=slope,
        steadyStatePeakRatioThreshold=0.85,
        throughputSlopePercentPerMinuteThreshold=-1.0,
        steadyStatePeakThresholdBreached=steady_ratio < 0.85,
        throughputSlopeThresholdBreached=slope < -1.0,
        intraRunThroughputThresholdBreached=steady_ratio < 0.85 or slope < -1.0,
        throughput={
            "elapsedSeconds": 360,
            # Samples derive from the fixture's rate so the trended median interval
            # cannot drift out of sync with the whole-run mean.
            "messagesPerSecondSamples": [messages_per_second] * 3,
        },
    )
    value.update(overrides)
    return value


def stall_history_runs():
    """Mean-only history reproducing the txn band from #2467: median 333, band 306-360."""
    return [
        history_run(1, messages_per_second=319.5),
        history_run(2, messages_per_second=333.0),
        history_run(3, messages_per_second=346.5),
        history_run(
            4,
            messages_per_second=250.0,
            messagesPerSecondTrend="regression",
        ),
    ]


def client_metric(evaluations, metric, client):
    """First evaluation for a metric whose scenario label names the client."""
    return next(
        item for item in evaluations
        if item["metric"] == metric and item["scenario"].split(" / ")[1] == client
    )


class StressTrendTests(unittest.TestCase):
    def test_steady_roundtrip_identity_uses_window_not_dynamic_message_count(self):
        dekaf = result(
            scenario="producer-roundtrip-steady",
            client="Dekaf",
            roundTripSteadySeconds=60,
            roundTripValidation={"expectedMessages": 8_000_000},
        )
        confluent = result(
            scenario="producer-roundtrip-steady",
            client="Confluent",
            roundTripSteadySeconds=60,
            roundTripValidation={"expectedMessages": 10_000_000},
        )

        self.assertNotEqual(_identity(dekaf), _identity(confluent))
        self.assertEqual(_pair_identity(dekaf), _pair_identity(confluent))
        self.assertIn(60, _pair_identity(dekaf))
        self.assertNotIn(8_000_000, _pair_identity(dekaf))

    def test_paired_latency_product_bars_warn_without_failing(self):
        confluent = result(
            client="Confluent",
            latency={"p50Us": 10_000, "p99Us": 50_000},
        )
        dekaf = result(
            client="Dekaf",
            latency={"p50Us": 15_000, "p99Us": 150_000},
        )

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": []},
            [confluent, dekaf],
            "2026-07-01T02:00:00Z",
        )

        bars = [item for item in evaluations if item.get("latencyThreshold")]
        self.assertFalse(should_fail)
        self.assertEqual(2, len(bars))
        by_metric = {item["metric"]: item for item in bars}
        self.assertFalse(by_metric["latencyP50Ratio"]["thresholdBreach"])
        self.assertTrue(by_metric["latencyP99Ratio"]["thresholdBreach"])
        self.assertTrue(all(item["failureEligible"] is False for item in bars))
        markdown = format_markdown(bars)
        self.assertIn("Product bar missed (warning)", markdown)
        self.assertNotIn("(fail)", markdown)
        with redirect_stdout(StringIO()) as annotations:
            emit_annotations(bars)
        self.assertIn("::warning", annotations.getvalue())
        self.assertNotIn("::error", annotations.getvalue())
        self.assertIn("Latency product bar missed", annotations.getvalue())

    def test_latency_percentiles_trend_for_dekaf_and_are_recorded_for_confluent(self):
        confluent = result(
            client="Confluent",
            latency={"p50Us": 6_000, "p95Us": 20_000, "p99Us": 40_000},
        )
        dekaf = result(
            client="Dekaf",
            latency={"p50Us": 9_000, "p95Us": 12_000, "p99Us": 15_000},
        )

        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": []},
            [confluent, dekaf],
            "2026-07-01T02:00:00Z",
        )

        self.assertFalse(should_fail)
        p50 = client_metric(evaluations, "deliveryLatencyP50Ms", "Dekaf")
        self.assertEqual("insufficient-history", p50["status"])
        self.assertAlmostEqual(9.0, p50["current"])
        self.assertAlmostEqual(
            12.0, client_metric(evaluations, "deliveryLatencyP95Ms", "Dekaf")["current"]
        )
        self.assertAlmostEqual(
            15.0, client_metric(evaluations, "deliveryLatencyP99Ms", "Dekaf")["current"]
        )
        ratio = client_metric(evaluations, "deliveryLatencyP50MsControlRatio", "Dekaf")
        self.assertAlmostEqual(1.5, ratio["current"])
        self.assertEqual("Delivery latency p50 ms / Confluent", ratio["metricLabel"])
        self.assertFalse(any(
            item["metric"].startswith("deliveryLatency")
            and item["scenario"].split(" / ")[1] == "Confluent"
            for item in evaluations
        ))

        observations = {
            item["client"]: item for item in updated["runs"][-1]["results"]
        }
        self.assertAlmostEqual(9.0, observations["Dekaf"]["deliveryLatencyP50Ms"])
        self.assertEqual(
            "insufficient-history", observations["Dekaf"]["deliveryLatencyP50MsTrend"]
        )
        self.assertAlmostEqual(6.0, observations["Confluent"]["deliveryLatencyP50Ms"])
        self.assertNotIn("deliveryLatencyP50MsTrend", observations["Confluent"])
        self.assertNotIn("environmentShiftSuspected", updated["runs"][-1])

    def latency_history_runs(self, dekaf_p50=8.0, confluent_p50=6.0):
        runs = []
        for index in range(1, 4):
            run = paired_history_run(index)
            run["results"][0]["deliveryLatencyP50Ms"] = dekaf_p50
            run["results"][0]["deliveryLatencyP50MsTrend"] = "stable"
            run["results"][1]["deliveryLatencyP50Ms"] = confluent_p50
            runs.append(run)
        warned = paired_history_run(4)
        warned["results"][0]["deliveryLatencyP50Ms"] = dekaf_p50 * 1.4
        warned["results"][0]["deliveryLatencyP50MsTrend"] = "regression"
        warned["results"][0]["deliveryLatencyP50MsControlRatioTrend"] = "regression"
        warned["results"][1]["deliveryLatencyP50Ms"] = confluent_p50
        runs.append(warned)
        return runs

    def test_repeated_latency_regression_fails_when_control_ratio_also_regresses(self):
        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": self.latency_history_runs()},
            [
                result(latency={"p50Us": 11_000}),
                result(client="Confluent", latency={"p50Us": 6_000}),
            ],
            "2026-07-01T02:00:00Z",
        )

        p50 = client_metric(evaluations, "deliveryLatencyP50Ms", "Dekaf")
        ratio = client_metric(evaluations, "deliveryLatencyP50MsControlRatio", "Dekaf")
        self.assertEqual("regression", p50["status"])
        self.assertTrue(p50["repeatedRegression"])
        self.assertTrue(p50["corroborated"])
        self.assertTrue(p50["failureEligible"])
        self.assertEqual("regression", ratio["status"])
        self.assertAlmostEqual(8.0, p50["median"])
        self.assertTrue(should_fail)
        self.assertIn("Repeated regression (fail)", format_markdown(evaluations))

    def test_repeated_latency_regression_is_control_normalized_when_confluent_moves_too(self):
        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": self.latency_history_runs()},
            [
                result(latency={"p50Us": 11_000}),
                result(client="Confluent", latency={"p50Us": 8_250}),
            ],
            "2026-07-01T02:00:00Z",
        )

        p50 = client_metric(evaluations, "deliveryLatencyP50Ms", "Dekaf")
        ratio = client_metric(evaluations, "deliveryLatencyP50MsControlRatio", "Dekaf")
        self.assertTrue(p50["repeatedRegression"])
        self.assertFalse(p50["corroborated"])
        self.assertFalse(p50["failureEligible"])
        self.assertEqual("stable", ratio["status"])
        self.assertFalse(should_fail)
        self.assertIn(
            "Repeated regression (control-normalized warning)",
            format_markdown(evaluations),
        )

    def test_first_latency_regression_warns_without_failing(self):
        runs = self.latency_history_runs()[:3]

        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(latency={"p50Us": 11_000}),
                result(client="Confluent", latency={"p50Us": 6_000}),
            ],
            "2026-07-01T02:00:00Z",
        )

        p50 = client_metric(evaluations, "deliveryLatencyP50Ms", "Dekaf")
        self.assertEqual("regression", p50["status"])
        self.assertFalse(p50["repeatedRegression"])
        self.assertFalse(p50["failureEligible"])
        self.assertFalse(should_fail)
        self.assertEqual(
            "regression", updated["runs"][-1]["results"][0]["deliveryLatencyP50MsTrend"]
        )

    def test_confluent_latency_regression_never_marks_environment_shift(self):
        runs = self.latency_history_runs()[:3]

        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(latency={"p50Us": 8_000}),
                result(client="Confluent", latency={"p50Us": 30_000}),
            ],
            "2026-07-01T02:00:00Z",
        )

        self.assertFalse(should_fail)
        self.assertFalse(any(item.get("environmentShiftSuspected") for item in evaluations))
        self.assertNotIn("environmentShiftSuspected", updated["runs"][-1])
        confluent = next(
            item for item in updated["runs"][-1]["results"] if item["client"] == "Confluent"
        )
        self.assertAlmostEqual(30.0, confluent["deliveryLatencyP50Ms"])
        self.assertNotIn("deliveryLatencyP50MsTrend", confluent)
        ratio = client_metric(evaluations, "deliveryLatencyP50MsControlRatio", "Dekaf")
        self.assertEqual("improvement", ratio["status"])

    def test_order_balanced_aggregate_trends_latency_geomean(self):
        samples = self.order_balanced_samples()
        samples[0]["latency"] = {"p50Us": 8_000}
        samples[3]["latency"] = {"p50Us": 12_500}
        samples[1]["latency"] = {"p50Us": 5_000}
        samples[2]["latency"] = {"p50Us": 5_000}

        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": []},
            samples,
            "2026-07-01T02:00:00Z",
        )

        p50_rows = [
            item for item in evaluations
            if item["metric"] == "deliveryLatencyP50Ms"
        ]
        self.assertEqual(1, len(p50_rows))
        self.assertNotIn("first", p50_rows[0]["scenario"])
        self.assertAlmostEqual(10.0, p50_rows[0]["current"])
        ratio = next(
            item for item in evaluations
            if item["metric"] == "deliveryLatencyP50MsControlRatio"
        )
        self.assertAlmostEqual(2.0, ratio["current"])
        ordered = [
            item for item in updated["runs"][-1]["results"]
            if item.get("pairedClientOrder") and item["client"] == "Dekaf"
        ]
        self.assertEqual({8.0, 12.5}, {item["deliveryLatencyP50Ms"] for item in ordered})
        self.assertTrue(all("deliveryLatencyP50MsTrend" not in item for item in ordered))

    def test_first_intra_run_threshold_breach_warns_without_failing(self):
        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": []},
            [intra_run_result()],
            "2026-07-01T02:00:00Z",
        )

        intra_run = [item for item in evaluations if item.get("thresholdBreach")]
        self.assertFalse(should_fail)
        self.assertEqual(
            {"steadyStatePeakRatio", "slopePercentPerMinute"},
            {item["metric"] for item in intra_run},
        )
        self.assertTrue(all(not item["repeatedRegression"] for item in intra_run))
        self.assertIn("Threshold breach (warning)", format_markdown(intra_run))
        current = updated["runs"][-1]["results"][0]
        self.assertEqual("regression", current["steadyStatePeakRatioTrend"])
        self.assertEqual("regression", current["slopePercentPerMinuteTrend"])

    def test_flat_in_band_steady_state_breach_is_not_failure(self):
        runs = [history_run(i) for i in range(1, 4)]
        runs.append(history_run(
            4,
            steadyStatePeakRatio=0.7,
            steadyStatePeakRatioTrend="regression",
            slopePercentPerMinute=0.1,
            slopePercentPerMinuteTrend="stable",
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [intra_run_result(steady_ratio=0.7, slope=0.1)],
            "2026-07-01T02:00:00Z",
        )

        steady = next(
            item for item in evaluations if item["metric"] == "steadyStatePeakRatio"
        )
        self.assertTrue(steady["repeatedRegression"])
        self.assertFalse(steady["corroborated"])
        self.assertFalse(steady["failureEligible"])
        self.assertFalse(should_fail)

    def test_second_consecutive_slope_breach_fails_for_dekaf(self):
        runs = [history_run(i) for i in range(1, 4)]
        runs.append(history_run(
            4,
            steadyStatePeakRatio=0.7,
            steadyStatePeakRatioTrend="regression",
            slopePercentPerMinute=-2.0,
            slopePercentPerMinuteTrend="regression",
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [intra_run_result(steady_ratio=0.7, slope=-2.5)],
            "2026-07-01T02:00:00Z",
        )

        slope = next(
            item for item in evaluations if item["metric"] == "slopePercentPerMinute"
        )
        self.assertTrue(slope["repeatedRegression"])
        self.assertTrue(slope["failureEligible"])
        self.assertIn("Repeated threshold breach (fail)", format_markdown([slope]))
        self.assertTrue(should_fail)

    def test_slope_breach_streak_spans_host_cpu_classes(self):
        # Slope is measured against the run's own peak, so the streak does not
        # reset when the next run lands on another host class.
        runs = [history_run(i) for i in range(1, 4)]
        runs.append(history_run(
            4,
            slopePercentPerMinute=-2.0,
            slopePercentPerMinuteTrend="regression",
            hostCpu="AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K)",
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [intra_run_result(
                steady_ratio=0.9,
                slope=-2.5,
                hostCpuModel="AMD Ryzen 9 7950X3D 16-Core Processor",
                hostL3CacheSize="32768K",
            )],
            "2026-07-01T02:00:00Z",
        )

        slope = next(
            item for item in evaluations if item["metric"] == "slopePercentPerMinute"
        )
        self.assertTrue(slope["repeatedRegression"])
        self.assertTrue(slope["failureEligible"])
        self.assertTrue(should_fail)

    def test_legacy_intra_run_value_preserves_breach_streak(self):
        runs = [history_run(i) for i in range(1, 4)]
        runs.append(history_run(
            4,
            steadyStatePeakRatio=0.7,
            slopePercentPerMinute=-2.0,
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [intra_run_result(steady_ratio=0.7, slope=-2.5)],
            "2026-07-01T02:00:00Z",
        )

        intra_run = [
            item for item in evaluations
            if item["metric"] in {"steadyStatePeakRatio", "slopePercentPerMinute"}
        ]
        self.assertTrue(all(item["repeatedRegression"] for item in intra_run))
        self.assertTrue(all(item["failureEligible"] for item in intra_run))
        self.assertTrue(should_fail)

    def test_second_corroborated_steady_state_breach_fails_for_dekaf(self):
        runs = [history_run(i) for i in range(1, 4)]
        runs.append(history_run(
            4,
            messages_per_second=700.0,
            messagesPerSecondTrend="regression",
            steadyStatePeakRatio=0.7,
            steadyStatePeakRatioTrend="regression",
            slopePercentPerMinute=0.1,
            slopePercentPerMinuteTrend="stable",
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [intra_run_result(
                steady_ratio=0.7,
                slope=0.1,
                messages_per_second=650.0,
            )],
            "2026-07-01T02:00:00Z",
        )

        steady = next(
            item for item in evaluations if item["metric"] == "steadyStatePeakRatio"
        )
        self.assertTrue(steady["repeatedRegression"])
        self.assertTrue(steady["corroborated"])
        self.assertTrue(steady["failureEligible"])
        self.assertTrue(should_fail)

    def test_confluent_intra_run_breaches_warn_but_never_fail(self):
        runs = [
            history_run(
                i,
                client="Confluent",
                steadyStatePeakRatio=0.7,
                steadyStatePeakRatioTrend="regression",
                slopePercentPerMinute=-2.0,
                slopePercentPerMinuteTrend="regression",
            )
            for i in range(1, 5)
        ]

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [intra_run_result(client="Confluent", steady_ratio=0.7, slope=-2.5)],
            "2026-07-01T02:00:00Z",
        )

        intra_run = [item for item in evaluations if item.get("thresholdBreach")]
        self.assertTrue(all(item["repeatedRegression"] for item in intra_run))
        self.assertTrue(all(not item["failureEligible"] for item in intra_run))
        self.assertNotIn("(fail)", format_markdown(intra_run))
        self.assertFalse(should_fail)

    def test_confluent_baseline_regressions_mark_environment_shift_but_never_fail(self):
        runs = [
            history_run(i, client="Confluent")
            for i in range(1, 4)
        ]
        runs.append(history_run(
            4,
            messages_per_second=700.0,
            client="Confluent",
            messagesPerSecondTrend="regression",
        ))

        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(client="Confluent", messages_per_second=650.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertTrue(throughput["repeatedRegression"])
        self.assertFalse(throughput["failureEligible"])
        self.assertTrue(throughput["environmentShiftSuspected"])
        self.assertTrue(
            updated["runs"][-1]["results"][0]["environmentShiftSuspected"]
        )
        self.assertIn("Environment shift suspected", format_markdown(evaluations))
        with redirect_stdout(StringIO()) as annotations:
            emit_annotations(evaluations)
        self.assertIn("::warning", annotations.getvalue())
        self.assertIn("Environment shift suspected", annotations.getvalue())
        self.assertFalse(should_fail)

    def test_environment_shift_excludes_only_the_regressed_lane(self):
        runs = []
        for index in range(1, 4):
            run = history_run(index, client="Confluent")
            run["results"].append({
                **run["results"][0],
                "scenario": "consumer",
                "client": "Dekaf",
            })
            runs.append(run)
        previous = history_run(
            4,
            messages_per_second=700.0,
            client="Confluent",
            messagesPerSecondTrend="regression",
        )
        previous["results"].append({
            **previous["results"][0],
            "scenario": "consumer",
            "client": "Dekaf",
        })
        runs.append(previous)

        _, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(client="Confluent", messages_per_second=650.0),
                result(client="Dekaf", messages_per_second=1_000.0),
                result(client="Dekaf (3conn)", messages_per_second=1_500.0),
                result(scenario="consumer", messages_per_second=1_000.0),
            ],
            "2026-07-01T02:00:00Z",
        )

        current = updated["runs"][-1]
        flagged = {
            (observation["scenario"], observation["client"])
            for observation in current["results"]
            if observation.get("environmentShiftSuspected")
        }
        # Every client and connection variant that shared the producer VM is
        # excluded; the consumer lane ran on its own VM and keeps its baseline.
        self.assertEqual(
            {("producer", "Confluent"), ("producer", "Dekaf"), ("producer", "Dekaf (3conn)")},
            flagged,
        )
        self.assertFalse(should_fail)

    def test_separate_lane_job_is_its_own_vm_for_environment_shift(self):
        runs = []
        for index in range(1, 4):
            runs.append(history_run(index, client="Confluent"))
        previous = history_run(
            4,
            messages_per_second=700.0,
            client="Confluent",
            messagesPerSecondTrend="regression",
        )
        runs.append(previous)

        _, updated, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(client="Confluent", messages_per_second=650.0),
                result(client="Dekaf", messages_per_second=1_000.0),
                result(client="Dekaf (3conn)", messages_per_second=1_500.0, laneJob="variants"),
            ],
            "2026-07-01T02:00:00Z",
        )

        current = updated["runs"][-1]
        flagged = {
            observation["client"]
            for observation in current["results"]
            if observation.get("environmentShiftSuspected")
        }
        # The full-run variants job (#5038) ran on another VM, so the paired
        # lane's regressed control says nothing about it.
        self.assertEqual({"Confluent", "Dekaf"}, flagged)
        variants = next(item for item in current["results"] if item["client"] == "Dekaf (3conn)")
        self.assertEqual("variants", variants["laneJob"])
        # The series identity ignores the job, so the row continues the 3conn
        # history recorded while the pass still shared the paired VM.
        self.assertEqual(
            _identity(result(client="Dekaf (3conn)")),
            _identity(result(client="Dekaf (3conn)", laneJob="variants")),
        )
        self.assertNotEqual(
            _pair_identity(result(client="Confluent")),
            _pair_identity(result(client="Dekaf (3conn)", laneJob="variants")),
        )

    def test_suite_wide_host_shift_downgrades_separate_lane_job_regression(self):
        runs = self.host_shift_runs()
        for index, run in enumerate(runs, start=1):
            run["results"].append(history_run(
                index, messages_per_second=2_000_000.0, cpu_micros_per_message=0.7,
                client="Dekaf (3conn)", laneJob="variants",
                **({"messagesPerSecondTrend": "regression"} if index == 4 else {}),
            )["results"][0])
        results = self.host_shift_results(self.SHIFTED_PAIRED_LANES)
        results.append(result(1_400_000.0, 0.7, client="Dekaf (3conn)", laneJob="variants"))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs}, results, "2026-11-23T08:29:33Z",
        )

        variants_rate = next(
            item for item in evaluations
            if item["scenario"].startswith("producer / Dekaf (3conn) /")
            and item["metric"] == "messagesPerSecond"
        )
        # Without a same-VM control, a host-pool shift downgrades the variants
        # job's repeated regression to a warning, like any unpaired lane.
        self.assertTrue(variants_rate["repeatedRegression"])
        self.assertTrue(variants_rate["environmentShiftSuspected"])
        self.assertFalse(variants_rate["failureEligible"])
        self.assertFalse(should_fail)

    # Subset of run 45138753885 (#4256): all six regressed controls, two stable
    # controls, and unpaired consumer-batch. The full run has one more stable
    # control in producer-roundtrip-steady.
    SHIFTED_PAIRED_LANES = (
        ("producer", 1),
        ("producer", 3),
        ("producer-idempotent", 1),
        ("producer-idempotent", 3),
        ("producer-acks-all", 1),
        ("consumer", 1),
    )
    STABLE_PAIRED_LANES = (("producer-acks-all", 3), ("producer-transactional", 3))

    def host_shift_runs(self):
        lanes = self.SHIFTED_PAIRED_LANES + self.STABLE_PAIRED_LANES
        runs = []
        for index in range(1, 5):
            observations = []
            for scenario, brokers in lanes:
                for client, rate, cpu in (("Dekaf", 1_500_000.0, 0.8), ("Confluent", 1_000_000.0, 1.5)):
                    observations.append(history_run(
                        index,
                        messages_per_second=rate,
                        cpu_micros_per_message=cpu,
                        scenario=scenario,
                        client=client,
                        brokerCount=brokers,
                    )["results"][0])
            # consumer-batch's previous excursion (2026-09-06, 0.781 μs/msg).
            batch_cpu = 0.781 if index == 4 else 0.73
            batch_trends = {"cpuMicrosPerMessageTrend": "regression"} if index == 4 else {}
            observations.append(history_run(
                index,
                messages_per_second=1_600_000.0,
                cpu_micros_per_message=batch_cpu,
                scenario="consumer-batch",
                **batch_trends,
            )["results"][0])
            runs.append({"runStartedAtUtc": f"2026-09-{index:02d}T02:00:00Z", "results": observations})
        return runs

    def host_shift_results(self, shifted_lanes):
        results = []
        for scenario, brokers in self.SHIFTED_PAIRED_LANES + self.STABLE_PAIRED_LANES:
            factor = 0.75 if (scenario, brokers) in shifted_lanes else 1.0
            results.append(result(
                1_500_000.0 * factor, 0.8 / factor, scenario=scenario, brokerCount=brokers,
            ))
            results.append(result(
                1_000_000.0 * factor,
                1.5 / factor,
                scenario=scenario,
                client="Confluent",
                brokerCount=brokers,
            ))
        results.append(result(1_566_082.0, 0.868, scenario="consumer-batch"))
        return results

    def test_suite_wide_host_shift_downgrades_unpaired_lane_regression(self):
        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": self.host_shift_runs()},
            self.host_shift_results(self.SHIFTED_PAIRED_LANES),
            "2026-11-23T08:29:33Z",
        )

        batch_cpu = next(
            item for item in evaluations
            if item["scenario"].startswith("consumer-batch")
            and item["metric"] == "cpuMicrosPerMessage"
        )
        self.assertTrue(batch_cpu["repeatedRegression"])
        self.assertTrue(batch_cpu["environmentShiftSuspected"])
        self.assertFalse(batch_cpu["failureEligible"])
        self.assertFalse(should_fail)
        batch_observation = next(
            item for item in updated["runs"][-1]["results"]
            if item["scenario"] == "consumer-batch"
        )
        self.assertTrue(batch_observation["environmentShiftSuspected"])
        # Clean paired lanes keep feeding their baselines.
        self.assertFalse(any(
            item.get("environmentShiftSuspected")
            for item in updated["runs"][-1]["results"]
            if (item["scenario"], item["brokerCount"]) in self.STABLE_PAIRED_LANES
        ))
        markdown = format_markdown(evaluations)
        self.assertIn(
            "| consumer-batch / Dekaf / 1 broker / 1000B / 15m | CPU μs/msg | 0.87 |",
            markdown,
        )
        self.assertNotIn("Repeated regression (fail)", markdown)

    def test_lane_local_shift_keeps_unpaired_lane_gate(self):
        # Two of eight paired lanes regressed: lane-local noise, not a host change.
        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": self.host_shift_runs()},
            self.host_shift_results(self.SHIFTED_PAIRED_LANES[:2]),
            "2026-11-23T08:29:33Z",
        )

        batch_cpu = next(
            item for item in evaluations
            if item["scenario"].startswith("consumer-batch")
            and item["metric"] == "cpuMicrosPerMessage"
        )
        self.assertTrue(batch_cpu["failureEligible"])
        self.assertNotIn("environmentShiftSuspected", batch_cpu)
        self.assertTrue(should_fail)
        self.assertFalse(any(
            item.get("environmentShiftSuspected")
            for item in updated["runs"][-1]["results"]
            if item["scenario"] == "consumer-batch"
        ))

    def host_shift_intra_run(self, shifted_lanes):
        # Run 48772487105 (#5044): consumer-batch's steady state sagged under
        # shared-host contention for a second run while the controls shifted.
        runs = self.host_shift_runs()
        batch = next(
            item for item in runs[-1]["results"] if item["scenario"] == "consumer-batch"
        )
        batch.update({
            "steadyStatePeakRatio": 0.7,
            "steadyStatePeakRatioTrend": "regression",
            "slopePercentPerMinute": -2.0,
            "slopePercentPerMinuteTrend": "regression",
        })
        results = self.host_shift_results(shifted_lanes)[:-1]
        results.append(intra_run_result(
            steady_ratio=0.7,
            slope=-2.5,
            messages_per_second=1_600_000.0,
            scenario="consumer-batch",
            cpuMicrosPerMessage=0.73,
        ))
        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            results,
            "2026-11-23T08:29:33Z",
        )
        breaches = [
            item for item in evaluations
            if item["scenario"].startswith("consumer-batch") and item.get("thresholdBreach")
        ]
        self.assertEqual(
            {"steadyStatePeakRatio", "slopePercentPerMinute"},
            {item["metric"] for item in breaches},
        )
        self.assertTrue(all(item["repeatedRegression"] for item in breaches))
        return evaluations, breaches, should_fail

    def test_suite_wide_host_shift_downgrades_unpaired_intra_run_breach(self):
        evaluations, breaches, should_fail = self.host_shift_intra_run(
            self.SHIFTED_PAIRED_LANES
        )

        for item in breaches:
            self.assertTrue(item["environmentShiftSuspected"])
            self.assertFalse(item["failureEligible"])
        self.assertFalse(should_fail)
        markdown = format_markdown(evaluations)
        self.assertIn("Threshold breach (environment shift suspected, warning)", markdown)
        self.assertNotIn("Repeated threshold breach (fail)", markdown)
        with redirect_stdout(StringIO()) as annotations:
            emit_annotations(breaches)
        self.assertNotIn("::error", annotations.getvalue())
        self.assertIn(
            "Intra-run threshold breach (environment shift suspected)",
            annotations.getvalue(),
        )

    def test_lane_local_shift_keeps_unpaired_intra_run_gate(self):
        _, breaches, should_fail = self.host_shift_intra_run(
            self.SHIFTED_PAIRED_LANES[:2]
        )

        slope = next(item for item in breaches if item["metric"] == "slopePercentPerMinute")
        self.assertNotIn("environmentShiftSuspected", slope)
        self.assertTrue(slope["failureEligible"])
        self.assertTrue(should_fail)

    def test_environment_shifted_prior_run_does_not_arm_repeated_regression(self):
        # producer / 3 brokers in #5044: an env-shifted regression (the control
        # dropped too) followed by a clean run whose ratio regressed.
        runs = [paired_history_run(i) for i in range(1, 4)]
        shifted = paired_history_run(
            4,
            dekaf_messages_per_second=700.0,
            confluent_messages_per_second=350.0,
            messagesPerSecondTrend="regression",
            steadyStatePeakRatio=0.7,
            steadyStatePeakRatioTrend="regression",
            slopePercentPerMinute=-2.0,
            slopePercentPerMinuteTrend="regression",
        )
        shifted["results"][1]["messagesPerSecondTrend"] = "regression"
        runs.append(shifted)

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                intra_run_result(steady_ratio=0.7, slope=-2.5, messages_per_second=550.0),
                result(client="Confluent", messages_per_second=500.0),
            ],
            "2026-07-01T02:00:00Z",
        )

        throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        ratio = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        )
        slope = client_metric(evaluations, "slopePercentPerMinute", "Dekaf")
        self.assertEqual("regression", throughput["status"])
        self.assertEqual("regression", ratio["status"])
        self.assertFalse(throughput["repeatedRegression"])
        self.assertFalse(throughput["failureEligible"])
        self.assertTrue(slope["thresholdBreach"])
        self.assertFalse(slope["repeatedRegression"])
        self.assertFalse(slope["failureEligible"])
        self.assertFalse(should_fail)
        self.assertNotIn("(fail)", format_markdown(evaluations))

    def test_clean_regression_before_a_shift_still_arms_repeated_regression(self):
        runs = [paired_history_run(i) for i in range(1, 4)]
        runs.append(paired_history_run(
            4, dekaf_messages_per_second=550.0, messagesPerSecondTrend="regression",
        ))
        shifted = paired_history_run(
            5,
            dekaf_messages_per_second=400.0,
            confluent_messages_per_second=350.0,
            messagesPerSecondTrend="regression",
        )
        shifted["results"][1]["messagesPerSecondTrend"] = "regression"
        runs.append(shifted)

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(messages_per_second=550.0),
                result(client="Confluent", messages_per_second=500.0),
            ],
            "2026-07-01T02:00:00Z",
        )

        throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        self.assertTrue(throughput["repeatedRegression"])
        self.assertTrue(throughput["failureEligible"])
        self.assertTrue(should_fail)

    def test_pruned_run_keeps_its_recorded_suite_shift_verdict(self):
        # Two of eight controls regressed: lane-local. Pruning later drops the
        # six stable control series, leaving two regressed controls out of two;
        # the recorded counts keep the unpaired lane out of a suite-wide shift.
        _, updated, _ = evaluate_and_update(
            {"version": 1, "runs": self.host_shift_runs()},
            self.host_shift_results(self.SHIFTED_PAIRED_LANES[:2]),
            "2026-11-23T08:29:33Z",
        )
        run = updated["runs"][-1]
        self.assertEqual(8, len(run["controlLanes"]["pairedLanes"]))
        self.assertEqual(2, run["controlLanes"]["regressed"])
        kept_lanes = set(self.SHIFTED_PAIRED_LANES[:2])
        pruned = {
            **run,
            "results": [
                item for item in run["results"]
                if item["scenario"] == "consumer-batch"
                or (item["scenario"], item["brokerCount"]) in kept_lanes
            ],
        }

        def reload(history_run_entry):
            _, reloaded, _ = evaluate_and_update(
                {"version": 1, "runs": [json.loads(json.dumps(history_run_entry))]},
                [result(scenario="consumer-batch")],
                "2026-11-30T02:00:00Z",
            )
            return reloaded["runs"][0]

        def flagged_scenarios(entry):
            return {item["scenario"] for item in entry["results"] if item.get("environmentShiftSuspected")}

        self.assertEqual({"producer"}, flagged_scenarios(reload(pruned)))
        # Legacy rows cannot establish the original denominator. Across loads
        # keep the two producer lanes flagged without excluding consumer-batch.
        legacy = {key: value for key, value in pruned.items() if key != "controlLanes"}
        for _ in range(2):
            legacy = reload(legacy)
            self.assertEqual({"producer"}, flagged_scenarios(legacy))
            self.assertNotIn("controlLanes", legacy)

    def test_pruned_control_keeps_its_lane_paired(self):
        # Six of eight controls regressed: suite-wide, so only unpaired lanes and
        # the regressed paired lanes are flagged. Pruning later drops a stable
        # paired lane's Confluent row but keeps its Dekaf row; the recorded
        # paired lanes keep that row paired, so it stays a usable baseline.
        _, updated, _ = evaluate_and_update(
            {"version": 1, "runs": self.host_shift_runs()},
            self.host_shift_results(self.SHIFTED_PAIRED_LANES),
            "2026-11-23T08:29:33Z",
        )
        run = updated["runs"][-1]
        stable_scenario, stable_brokers = self.STABLE_PAIRED_LANES[0]

        def is_stable_lane(item):
            return item["scenario"] == stable_scenario and item["brokerCount"] == stable_brokers

        pruned = {
            **run,
            "results": [
                item for item in run["results"]
                if not (is_stable_lane(item) and item["client"] == "Confluent")
            ],
        }
        _, reloaded, _ = evaluate_and_update(
            {"version": 1, "runs": [json.loads(json.dumps(pruned))]},
            [result(scenario="consumer-batch")],
            "2026-11-30T02:00:00Z",
        )
        stable_dekaf = next(
            item for item in reloaded["runs"][0]["results"] if is_stable_lane(item)
        )
        self.assertNotIn("environmentShiftSuspected", stable_dekaf)
        batch = next(
            item for item in reloaded["runs"][0]["results"]
            if item["scenario"] == "consumer-batch"
        )
        self.assertTrue(batch["environmentShiftSuspected"])

    def test_baseline_only_uses_runs_on_the_same_host_cpu_class(self):
        # One CPU model, two L3 classes (a 7950X3D VM on either CCD): the fast
        # class's history must not turn a slow-class run into a regression.
        fast = "AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K)"
        slow = {"hostCpuModel": "AMD Ryzen 9 7950X3D 16-Core Processor", "hostL3CacheSize": "32768K"}
        history = {"version": 1, "runs": [paired_history_run(i, 1300.0, 500.0) for i in range(1, 4)]}
        for run in history["runs"]:
            for item in run["results"]:
                item["hostCpu"] = fast

        evaluations, _, failed = evaluate_and_update(
            history,
            [result(1000.0, **slow), result(500.0, client="Confluent", **slow)],
            "2026-07-01T02:00:00Z",
        )

        self.assertFalse(failed)
        throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        ratio = client_metric(evaluations, "messagesPerSecondControlRatio", "Dekaf")
        self.assertEqual("insufficient-history", throughput["status"])
        self.assertEqual(0, throughput["baselineCount"])
        self.assertEqual("insufficient-history", ratio["status"])
        self.assertEqual(0, ratio["baselineCount"])

    def test_returning_host_keeps_clean_baselines_and_previous_regression(self):
        history = {"version": 1, "runs": []}

        def record(host, throughput, day):
            return evaluate_and_update(
                history,
                [result(throughput, hostCpuModel=host),
                 result(500.0, client="Confluent", hostCpuModel=host)],
                f"2026-07-{day:02d}T02:00:00Z",
            )

        for day in range(1, 4):
            _, history, _ = record("A", 1000.0, day)
        _, history, _ = record("A", 800.0, 4)
        for day in range(5, 5 + HISTORY_LIMIT):
            _, history, _ = record("B", 1300.0, day)

        evaluations, _, failed = record("A", 800.0, 5 + HISTORY_LIMIT)

        for metric in ("messagesPerSecond", "messagesPerSecondControlRatio"):
            evaluation = client_metric(evaluations, metric, "Dekaf")
            self.assertEqual(3, evaluation["baselineCount"])
            self.assertEqual("regression", evaluation["status"])
        self.assertTrue(failed)

    def test_same_host_cpu_class_history_still_gates(self):
        host = {"hostCpuModel": "AMD Ryzen 9 7950X3D 16-Core Processor", "hostL3CacheSize": "32768K"}
        label = "AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K)"
        other = "AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K)"
        runs = [paired_history_run(i, 1000.0, 500.0) for i in range(1, 4)]
        # Interleaved runs on another class and without a recorded host do not
        # join the band, so the same-class band stays tight.
        runs.insert(1, paired_history_run(10, 1400.0, 500.0))
        runs.insert(3, paired_history_run(11, 1300.0, 500.0))
        for index, run in enumerate(runs):
            for item in run["results"]:
                if index == 1:
                    item["hostCpu"] = other
                elif index != 3:
                    item["hostCpu"] = label

        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(800.0, **host), result(500.0, client="Confluent", **host)],
            "2026-07-01T02:00:00Z",
        )

        throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        ratio = client_metric(evaluations, "messagesPerSecondControlRatio", "Dekaf")
        self.assertEqual(3, throughput["baselineCount"])
        self.assertEqual(1000.0, throughput["median"])
        self.assertEqual("regression", throughput["status"])
        self.assertEqual(3, ratio["baselineCount"])
        self.assertEqual(2.0, ratio["median"])
        self.assertEqual("regression", ratio["status"])

    def test_host_cpu_is_recorded_and_reported(self):
        host = {"hostCpuModel": "AMD EPYC 9454P 48-Core Processor", "hostL3CacheSize": "32768K"}
        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": [history_run(i) for i in range(1, 4)]},
            [
                result(**host),
                result(client="Confluent", **host),
                result(scenario="consumer"),
            ],
            "2026-07-01T02:00:00Z",
        )

        producer, control, consumer = updated["runs"][-1]["results"]
        self.assertEqual("AMD EPYC 9454P 48-Core Processor (L3 32768K)", producer["hostCpu"])
        self.assertEqual(producer["hostCpu"], control["hostCpu"])
        self.assertNotIn("hostCpu", consumer)
        # The Dekaf row and its Confluent control share one lane, so one VM.
        self.assertIn(
            "- AMD EPYC 9454P 48-Core Processor (L3 32768K): 1 lane(s)",
            format_markdown(evaluations),
        )

    def test_stale_run_wide_shift_flags_are_rederived_on_load(self):
        # History written by the old run-wide rule carries flags on every
        # observation and on the run; only lanes whose Confluent control
        # actually regressed keep them, so the frozen baselines thaw.
        runs = []
        for index in range(1, 5):
            run = paired_history_run(index)
            run["environmentShiftSuspected"] = True
            for observation in run["results"]:
                observation["environmentShiftSuspected"] = True
            runs.append(run)

        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(), result(client="Confluent", messages_per_second=500.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        self.assertEqual(4, throughput["baselineCount"])
        self.assertEqual("stable", throughput["status"])
        for run in updated["runs"]:
            self.assertNotIn("environmentShiftSuspected", run)
            self.assertTrue(all(
                "environmentShiftSuspected" not in observation
                for observation in run["results"]
            ))

    def test_clean_lane_in_shifted_run_still_feeds_absolute_and_ratio_baselines(self):
        runs = [paired_history_run(i) for i in range(1, 4)]
        shifted = paired_history_run(4, dekaf_messages_per_second=1000.0)
        # The consumer lane regressed in run 4; the producer lane stayed clean
        # and must keep contributing to both the absolute and the ratio band.
        shifted["results"].append({
            **shifted["results"][1],
            "scenario": "consumer",
            "messagesPerSecond": 200.0,
            "messagesPerSecondTrend": "regression",
            "environmentShiftSuspected": True,
        })
        runs.append(shifted)

        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(), result(client="Confluent", messages_per_second=500.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        ratio = client_metric(evaluations, "messagesPerSecondControlRatio", "Dekaf")
        self.assertEqual(4, throughput["baselineCount"])
        self.assertEqual(4, ratio["baselineCount"])

    def test_paired_proportional_regressions_do_not_fail_when_control_ratio_is_stable(self):
        runs = [paired_history_run(i) for i in range(1, 4)]
        runs.append(paired_history_run(
            4,
            dekaf_messages_per_second=700.0,
            confluent_messages_per_second=350.0,
            messagesPerSecondTrend="regression",
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(messages_per_second=650.0),
                result(client="Confluent", messages_per_second=325.0),
            ],
            "2026-07-01T02:00:00Z",
        )

        dekaf_throughput = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecond"
            and item["scenario"].split(" / ")[1] == "Dekaf"
        )
        ratio = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        )
        self.assertTrue(dekaf_throughput["repeatedRegression"])
        self.assertFalse(dekaf_throughput["corroborated"])
        self.assertFalse(dekaf_throughput["failureEligible"])
        self.assertEqual("stable", ratio["status"])
        self.assertFalse(should_fail)

    def order_balanced_samples(
        self,
        dekaf_first=2000.0,
        dekaf_second=3000.0,
        confluent_first=1000.0,
        confluent_second=2000.0,
    ):
        return [
            result(
                messages_per_second=dekaf_first,
                pairedClientOrder="dekaf-first",
                pairedSampleCount=2,
            ),
            result(
                client="Confluent",
                messages_per_second=confluent_first,
                pairedClientOrder="dekaf-first",
                pairedSampleCount=2,
            ),
            result(
                client="Confluent",
                messages_per_second=confluent_second,
                pairedClientOrder="confluent-first",
                pairedSampleCount=2,
            ),
            result(
                messages_per_second=dekaf_second,
                pairedClientOrder="confluent-first",
                pairedSampleCount=2,
            ),
        ]

    def test_order_balanced_pair_trends_as_single_geomean_aggregate(self):
        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": []},
            self.order_balanced_samples(),
            "2026-07-01T02:00:00Z",
        )

        throughput = [
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        ]
        self.assertEqual(2, len(throughput))
        self.assertAlmostEqual(
            (2000.0 * 3000.0) ** 0.5,
            client_metric(evaluations, "messagesPerSecond", "Dekaf")["current"],
        )
        self.assertAlmostEqual(
            (1000.0 * 2000.0) ** 0.5,
            client_metric(evaluations, "messagesPerSecond", "Confluent")["current"],
        )

        ratios = [
            item["current"]
            for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        ]
        self.assertEqual(1, len(ratios))
        self.assertAlmostEqual(3.0 ** 0.5, ratios[0])

        recorded = updated["runs"][-1]["results"]
        aggregates = [
            item for item in recorded if item.get("orderBalancedAggregate")
        ]
        self.assertEqual(2, len(aggregates))
        for aggregate in aggregates:
            self.assertIsNone(aggregate["pairedClientOrder"])
            self.assertEqual(2, aggregate["pairedSampleCount"])
        diagnostics = [
            item for item in recorded if item.get("pairedClientOrder") is not None
        ]
        self.assertEqual(4, len(diagnostics))
        for diagnostic in diagnostics:
            self.assertIn("messagesPerSecond", diagnostic)
            self.assertNotIn("messagesPerSecondTrend", diagnostic)

    def test_order_balanced_aggregate_attaches_to_plain_label_history(self):
        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": [history_run(i, 2449.0) for i in range(1, 5)]},
            self.order_balanced_samples(),
            "2026-07-01T02:00:00Z",
        )

        dekaf_throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        self.assertEqual(4, dekaf_throughput["baselineCount"])
        self.assertEqual("stable", dekaf_throughput["status"])

    def test_newly_balanced_lanes_continue_their_single_order_history(self):
        # #5045 moves these lanes from one alternating order to both orders per run.
        for scenario, brokers in (("producer", 3), ("producer-acks-all", 3), ("consumer", 1)):
            with self.subTest(scenario=scenario, brokers=brokers):
                lane = {"scenario": scenario, "brokerCount": brokers}
                runs = []
                for index in range(1, 5):
                    run = paired_history_run(index, 2449.0, 1414.0, **lane)
                    run["results"][1].update(lane)
                    runs.append(run)
                samples = [{**sample, **lane} for sample in self.order_balanced_samples()]

                evaluations, updated, should_fail = evaluate_and_update(
                    {"version": 1, "runs": runs}, samples, "2026-07-01T02:00:00Z",
                )

                for client in ("Dekaf", "Confluent"):
                    throughput = client_metric(evaluations, "messagesPerSecond", client)
                    self.assertEqual(4, throughput["baselineCount"])
                    self.assertEqual("stable", throughput["status"])
                ratio = next(
                    item for item in evaluations
                    if item["metric"] == "messagesPerSecondControlRatio"
                )
                self.assertEqual(4, ratio["baselineCount"])
                self.assertFalse(should_fail)
                self.assertEqual(2, sum(
                    1 for item in updated["runs"][-1]["results"]
                    if item.get("orderBalancedAggregate")
                ))

    def test_order_balanced_aggregate_regression_flags_and_fails_when_repeated(self):
        runs = [paired_history_run(i, 2449.0, 1414.0) for i in range(1, 5)]
        regressed = self.order_balanced_samples(
            dekaf_first=1200.0,
            dekaf_second=1250.0,
        )

        first_evaluations, first_updated, first_should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            regressed,
            "2026-07-01T02:00:00Z",
        )
        first_dekaf = client_metric(first_evaluations, "messagesPerSecond", "Dekaf")
        self.assertEqual("regression", first_dekaf["status"])
        self.assertFalse(first_dekaf["repeatedRegression"])
        self.assertFalse(first_should_fail)

        second_evaluations, _, second_should_fail = evaluate_and_update(
            first_updated,
            regressed,
            "2026-07-08T02:00:00Z",
        )
        second_dekaf = client_metric(second_evaluations, "messagesPerSecond", "Dekaf")
        self.assertTrue(second_dekaf["repeatedRegression"])
        self.assertTrue(second_dekaf["failureEligible"])
        self.assertTrue(second_should_fail)

    def test_duplicate_order_sample_disables_balanced_aggregate(self):
        samples = self.order_balanced_samples() + [
            result(
                messages_per_second=9000.0,
                pairedClientOrder="dekaf-first",
                pairedSampleCount=2,
            ),
        ]

        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": []},
            samples,
            "2026-07-01T02:00:00Z",
        )

        dekaf_throughput = [
            item for item in evaluations
            if item["metric"] == "messagesPerSecond"
            and item["scenario"].split(" / ")[1] == "Dekaf"
        ]
        # The duplicated dekaf-first sample would weight that order more
        # heavily in a geomean, so the Dekaf family gets no aggregate and each
        # ordered sample trends on its own series instead.
        self.assertEqual(3, len(dekaf_throughput))
        for item in dekaf_throughput:
            self.assertIn("first", item["scenario"])
        recorded = updated["runs"][-1]["results"]
        self.assertFalse(any(
            item.get("orderBalancedAggregate") and item["client"] == "Dekaf"
            for item in recorded
        ))

    def ordered_history_run(self, index, dekaf_first, dekaf_second):
        base = {
            "scenario": "producer",
            "client": "Dekaf",
            "brokerCount": 1,
            "durationMinutes": 15,
            "messageSizeBytes": 1000,
            "pairedSampleCount": 2,
            "cpuMicrosPerMessage": 2.0,
        }
        return {
            "runStartedAtUtc": f"2026-06-{index:02d}T02:00:00Z",
            "results": [
                {
                    **base,
                    "pairedClientOrder": "dekaf-first",
                    "messagesPerSecond": dekaf_first,
                    "messagesPerSecondTrend": "stable",
                },
                {
                    **base,
                    "pairedClientOrder": "confluent-first",
                    "messagesPerSecond": dekaf_second,
                    "messagesPerSecondTrend": "stable",
                },
            ],
        }

    def test_stale_prerename_regression_is_not_repeated_across_ordered_runs(self):
        # Last pre-rename observation was a regression, but two healthy ordered
        # runs happened since: the fresh aggregate regression must not pair
        # with the stale verdict as "consecutive", and the interim geomeans
        # must extend the aggregate baseline.
        runs = [paired_history_run(i, 2449.0, 1414.0) for i in range(1, 5)]
        runs.append(paired_history_run(
            5, 1200.0, 1414.0, messagesPerSecondTrend="regression",
        ))
        runs.append(self.ordered_history_run(6, 2000.0, 3000.0))
        runs.append(self.ordered_history_run(7, 2000.0, 3000.0))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            self.order_balanced_samples(dekaf_first=1200.0, dekaf_second=1250.0),
            "2026-07-01T02:00:00Z",
        )

        dekaf = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        self.assertEqual("regression", dekaf["status"])
        self.assertFalse(dekaf["repeatedRegression"])
        self.assertFalse(dekaf["failureEligible"])
        self.assertEqual(6, dekaf["baselineCount"])
        self.assertFalse(should_fail)

    def ordered_paired_history_run(self, index, dekaf_rate, confluent_rate):
        def sample(client, order, rate):
            return {
                "scenario": "producer",
                "client": client,
                "brokerCount": 1,
                "durationMinutes": 15,
                "messageSizeBytes": 1000,
                "pairedClientOrder": order,
                "pairedSampleCount": 2,
                "messagesPerSecond": rate,
                "messagesPerSecondTrend": "stable",
                "messagesPerSecondControlRatioTrend": "stable",
            }

        return {
            "runStartedAtUtc": f"2026-06-{index:02d}T02:00:00Z",
            "results": [
                sample("Dekaf", "dekaf-first", dekaf_rate),
                sample("Confluent", "dekaf-first", confluent_rate),
                sample("Dekaf", "confluent-first", dekaf_rate),
                sample("Confluent", "confluent-first", confluent_rate),
            ],
        }

    def test_ratio_baseline_bridges_interim_ordered_runs(self):
        # The Dekaf/Confluent ratio settled at ~1.414 during four interim
        # ordered runs (Dekaf 2000 vs Confluent 1414), down from the stale
        # pre-rename 1.732. A later Dekaf absolute regression whose current
        # ratio matches the interim level must not be corroborated against
        # the stale pre-rename ratio band into a gate failure.
        runs = [paired_history_run(i, 2449.0, 1414.0) for i in range(1, 4)]
        for index in range(4, 8):
            runs.append(self.ordered_paired_history_run(index, 2000.0, 1414.0))

        regressed = self.order_balanced_samples(
            dekaf_first=1600.0,
            dekaf_second=1600.0,
            confluent_first=1131.4,
            confluent_second=1131.4,
        )

        _, first_updated, first_should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            regressed,
            "2026-07-01T02:00:00Z",
        )
        self.assertFalse(first_should_fail)

        second_evaluations, _, second_should_fail = evaluate_and_update(
            first_updated,
            regressed,
            "2026-07-08T02:00:00Z",
        )

        dekaf = client_metric(second_evaluations, "messagesPerSecond", "Dekaf")
        ratio = next(
            item for item in second_evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        )
        self.assertEqual("regression", dekaf["status"])
        # The first regressed run dropped the control too, so that run is
        # environment-shifted and cannot arm a repeated regression (#5044).
        self.assertFalse(dekaf["repeatedRegression"])
        self.assertEqual("stable", ratio["status"])
        self.assertFalse(dekaf["failureEligible"])
        self.assertFalse(second_should_fail)

    def test_3conn_ratio_baseline_bridges_interim_ordered_runs(self):
        # The order-less "Dekaf (3conn)" control kept running single-sample
        # through the rename window, but its Confluent control was ordered in
        # interim runs, so its ratio history skipped them. The reconstruction
        # must combine the order-less candidate with the ordered control
        # geomean so the restored current pairing is judged against the
        # interim ratio level (1.414), not only the stale pre-rename 2.0.
        def plain_3conn(rate):
            return {
                "scenario": "producer",
                "client": "Dekaf (3conn)",
                "brokerCount": 1,
                "durationMinutes": 15,
                "messageSizeBytes": 1000,
                "messagesPerSecond": rate,
                "messagesPerSecondTrend": "stable",
            }

        runs = []
        for index in range(1, 4):
            runs.append({
                "runStartedAtUtc": f"2026-06-{index:02d}T02:00:00Z",
                "results": [
                    plain_3conn(1000.0),
                    {**plain_3conn(500.0), "client": "Confluent"},
                ],
            })
        for index in range(4, 8):
            interim = self.ordered_paired_history_run(index, 2000.0, 707.0)
            interim["results"] = [
                item for item in interim["results"] if item["client"] == "Confluent"
            ] + [plain_3conn(1000.0)]
            runs.append(interim)

        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            self.order_balanced_samples(
                confluent_first=707.0,
                confluent_second=707.0,
            ) + [
                {
                    "scenario": "producer",
                    "client": "Dekaf (3conn)",
                    "brokerCount": 1,
                    "durationMinutes": 15,
                    "messageSizeBytes": 1000,
                    "effectiveMessagesPerSecond": 1000.0,
                    "cpuMicrosPerMessage": 2.0,
                    "throughput": {},
                },
            ],
            "2026-07-01T02:00:00Z",
        )

        ratio = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
            and "3conn" in item["scenario"]
        )
        self.assertEqual(7, ratio["baselineCount"])
        self.assertAlmostEqual(1000.0 / 707.0, ratio["current"])
        self.assertEqual("stable", ratio["status"])

    def test_unrenamed_control_series_is_untouched_by_order_aggregation(self):
        runs = [history_run(i) for i in range(1, 5)]
        for run in runs:
            run["results"].append({
                **run["results"][0],
                "client": "Dekaf (3conn)",
            })

        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            self.order_balanced_samples() + [
                result(client="Dekaf (3conn)", messages_per_second=1000.0),
            ],
            "2026-07-01T02:00:00Z",
        )

        control_throughput = client_metric(
            evaluations, "messagesPerSecond", "Dekaf (3conn)"
        )
        self.assertEqual(4, control_throughput["baselineCount"])
        self.assertEqual("stable", control_throughput["status"])
        control_observation = next(
            item for item in updated["runs"][-1]["results"]
            if item["client"] == "Dekaf (3conn)"
        )
        self.assertNotIn("orderBalancedAggregate", control_observation)

    def test_partial_order_pair_keeps_trending_on_its_own_series(self):
        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": []},
            [result(
                messages_per_second=1000.0,
                pairedClientOrder="dekaf-first",
                pairedSampleCount=2,
            )],
            "2026-07-01T02:00:00Z",
        )

        throughput = [
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        ]
        self.assertEqual(1, len(throughput))
        self.assertIn("dekaf-first", throughput[0]["scenario"])

    def test_metric_that_fails_to_aggregate_keeps_per_order_trending(self):
        samples = self.order_balanced_samples()
        samples[0]["cpuMicrosPerMessage"] = None  # Dekaf dekaf-first sample

        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": []},
            samples,
            "2026-07-01T02:00:00Z",
        )

        cpu = [
            item for item in evaluations if item["metric"] == "cpuMicrosPerMessage"
        ]
        dekaf_cpu = [
            item for item in cpu if item["scenario"].split(" / ")[1] == "Dekaf"
        ]
        # Dekaf CPU could not aggregate (one sample has no CPU data), so the
        # remaining ordered sample keeps trending on its own per-order series.
        self.assertEqual(1, len(dekaf_cpu))
        self.assertIn("confluent-first", dekaf_cpu[0]["scenario"])
        # Confluent CPU and both throughput series still trend via aggregates.
        confluent_cpu = client_metric(evaluations, "cpuMicrosPerMessage", "Confluent")
        self.assertNotIn("first", confluent_cpu["scenario"])
        dekaf_throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        self.assertNotIn("first", dekaf_throughput["scenario"])

    def test_ordered_sample_intra_run_breach_corroborated_by_family_aggregate(self):
        runs = [paired_history_run(i, 2449.0, 1414.0) for i in range(1, 5)]

        def samples(dekaf_first_rate, dekaf_second_rate):
            paired = dict(pairedClientOrder="dekaf-first", pairedSampleCount=2)
            return [
                intra_run_result(
                    steady_ratio=0.7,
                    slope=0.1,
                    messages_per_second=dekaf_first_rate,
                    **paired,
                ),
                result(
                    client="Confluent", messages_per_second=1414.0, **paired
                ),
                result(
                    client="Confluent",
                    messages_per_second=1414.0,
                    pairedClientOrder="confluent-first",
                    pairedSampleCount=2,
                ),
                result(
                    messages_per_second=dekaf_second_rate,
                    pairedClientOrder="confluent-first",
                    pairedSampleCount=2,
                ),
            ]

        def steady_breach(evaluations):
            return next(
                item for item in evaluations
                if item["metric"] == "steadyStatePeakRatio"
                and "dekaf-first" in item["scenario"]
            )

        healthy, _, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            samples(2449.0, 2449.0),
            "2026-07-01T02:00:00Z",
        )
        self.assertFalse(steady_breach(healthy)["corroborated"])

        regressed, _, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            samples(1200.0, 1250.0),
            "2026-07-01T02:00:00Z",
        )
        self.assertTrue(steady_breach(regressed)["corroborated"])

    def test_single_sample_order_does_not_split_existing_trend_history(self):
        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": [history_run(i) for i in range(1, 4)]},
            [result(
                messages_per_second=1000.0,
                pairedClientOrder="dekaf-first",
                pairedSampleCount=1,
            )],
            "2026-07-01T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(3, throughput["baselineCount"])

    def test_paired_dekaf_regression_fails_when_control_ratio_also_regresses(self):
        runs = [paired_history_run(i) for i in range(1, 4)]
        runs.append(paired_history_run(
            4,
            dekaf_messages_per_second=700.0,
            confluent_messages_per_second=350.0,
            messagesPerSecondTrend="regression",
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(messages_per_second=550.0),
                result(client="Confluent", messages_per_second=325.0),
            ],
            "2026-07-01T02:00:00Z",
        )

        dekaf_throughput = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecond"
            and item["scenario"].split(" / ")[1] == "Dekaf"
        )
        ratio = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        )
        self.assertTrue(dekaf_throughput["corroborated"])
        self.assertTrue(dekaf_throughput["failureEligible"])
        self.assertEqual("regression", ratio["status"])
        self.assertTrue(should_fail)

    def test_environment_shift_observations_do_not_enter_absolute_baseline(self):
        runs = [history_run(i) for i in range(1, 4)]
        # The exclusion is derived from the stored Confluent trend, not from a
        # persisted flag, so a rule change never needs a history migration.
        shifted = history_run(4, messages_per_second=5000.0)
        shifted["results"].append({
            **shifted["results"][0],
            "client": "Confluent",
            "messagesPerSecond": 100.0,
            "messagesPerSecondTrend": "regression",
        })
        runs.append(shifted)

        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=1000.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(3, throughput["baselineCount"])
        self.assertEqual(1000.0, throughput["median"])

    def test_accepted_baseline_metrics_enter_band_despite_environment_shift(self):
        runs = [history_run(i) for i in range(1, 4)]
        for index in range(4, 7):
            accepted = history_run(
                index, messages_per_second=800.0, cpu_micros_per_message=4.0
            )
            accepted["results"].append({
                **accepted["results"][0],
                "client": "Confluent",
                "messagesPerSecondTrend": "regression",
            })
            accepted["results"][0]["baselineAccepted"] = {
                "issue": 4882,
                "metrics": ["messagesPerSecond"],
            }
            runs.append(accepted)

        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=800.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        self.assertEqual(6, throughput["baselineCount"])
        self.assertEqual(900.0, throughput["median"])
        self.assertEqual("stable", throughput["status"])
        # Metrics the maintainer did not accept keep excluding the shifted runs.
        cpu = client_metric(evaluations, "cpuMicrosPerMessage", "Dekaf")
        self.assertEqual(3, cpu["baselineCount"])
        self.assertEqual(2.0, cpu["median"])
        self.assertTrue(updated["runs"][3]["results"][0]["environmentShiftSuspected"])

    def test_environment_shift_observations_do_not_enter_ratio_baseline(self):
        runs = [paired_history_run(i) for i in range(1, 4)]
        environment_shift = paired_history_run(
            4,
            dekaf_messages_per_second=5000.0,
            confluent_messages_per_second=1000.0,
        )
        environment_shift["results"][1]["messagesPerSecondTrend"] = "regression"
        runs.append(environment_shift)

        evaluations, _, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(), result(client="Confluent", messages_per_second=500.0)],
            "2026-07-01T02:00:00Z",
        )

        ratio = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        )
        self.assertEqual(3, ratio["baselineCount"])
        self.assertEqual(2.0, ratio["median"])

    def test_control_ratio_history_keeps_dekaf_connection_profiles_separate(self):
        runs = [
            paired_history_run(
                i,
                scenario="consumer",
                consumerConnectionsPerBroker=2,
            )
            for i in range(1, 4)
        ]
        for run in runs:
            run["results"][1]["consumerConnectionsPerBroker"] = 1

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(scenario="consumer", consumerConnectionsPerBroker=3),
                result(
                    scenario="consumer",
                    client="Confluent",
                    consumerConnectionsPerBroker=1,
                    messages_per_second=500.0,
                ),
            ],
            "2026-07-01T02:00:00Z",
        )

        ratio = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        )
        self.assertEqual(0, ratio["baselineCount"])
        self.assertEqual("insufficient-history", ratio["status"])
        self.assertFalse(should_fail)

    def test_empty_history_is_rejected(self):
        with self.assertRaisesRegex(ValueError, "Unsupported stress history version"):
            evaluate_and_update({}, [result()], "2026-07-01T02:00:00Z")

    def test_first_adverse_excursion_warns_without_failing(self):
        history = {"version": 1, "runs": [history_run(i) for i in range(1, 4)]}

        evaluations, updated, should_fail = evaluate_and_update(
            history,
            [result(messages_per_second=700.0, cpu_micros_per_message=3.0)],
            "2026-07-01T02:00:00Z",
        )

        self.assertFalse(should_fail)
        statuses = {item["metric"]: item["status"] for item in evaluations}
        self.assertEqual("regression", statuses["messagesPerSecond"])
        self.assertEqual("regression", statuses["cpuMicrosPerMessage"])
        current = updated["runs"][-1]["results"][0]
        self.assertEqual("regression", current["messagesPerSecondTrend"])
        self.assertEqual("regression", current["cpuMicrosPerMessageTrend"])

    def test_second_consecutive_regression_fails(self):
        runs = [history_run(i) for i in range(1, 4)]
        runs.append(history_run(
            4,
            messages_per_second=700.0,
            cpu_micros_per_message=3.0,
            messagesPerSecondTrend="regression",
            cpuMicrosPerMessageTrend="regression",
        ))

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=650.0, cpu_micros_per_message=3.2)],
            "2026-07-01T02:00:00Z",
        )

        self.assertTrue(should_fail)
        repeated = {item["metric"] for item in evaluations if item["repeatedRegression"]}
        self.assertEqual({"messagesPerSecond", "cpuMicrosPerMessage"}, repeated)

    def test_stall_distorted_mean_passes_when_median_interval_is_in_band(self):
        # Reproduces run 30441232202 producer-transactional (#2467): whole-run mean
        # 246 sits below the trailing band (~306-360) after a short shared stall,
        # while the sampled median interval 332 is dead on the historical median.
        runs = stall_history_runs()

        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(
                messages_per_second=246.0,
                medianIntervalMessagesPerSecond=332.0,
            )],
            "2026-07-29T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(332.0, throughput["current"])
        self.assertEqual(333.0, throughput["median"])
        self.assertEqual("stable", throughput["status"])
        self.assertFalse(should_fail)
        observation = updated["runs"][-1]["results"][0]
        self.assertEqual(246.0, observation["messagesPerSecond"])
        self.assertEqual(332.0, observation["medianIntervalMessagesPerSecond"])
        self.assertEqual("stable", observation["messagesPerSecondTrend"])

    def test_mean_only_result_still_fails_after_repeated_regression(self):
        # Result files without interval samples keep the pre-#2467 mean behavior:
        # the same numbers as the stall case above fail when no median is recorded.
        runs = stall_history_runs()

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=246.0)],
            "2026-07-29T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(246.0, throughput["current"])
        self.assertEqual("regression", throughput["status"])
        self.assertTrue(throughput["repeatedRegression"])
        self.assertTrue(should_fail)

    def test_median_interval_below_band_still_fails(self):
        # A genuine steady-state regression (median interval also below the band)
        # must keep failing.
        runs = stall_history_runs()

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(
                messages_per_second=246.0,
                medianIntervalMessagesPerSecond=250.0,
            )],
            "2026-07-29T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(250.0, throughput["current"])
        self.assertEqual("regression", throughput["status"])
        self.assertTrue(throughput["repeatedRegression"])
        self.assertTrue(should_fail)

    def test_history_median_interval_field_supplies_future_baselines(self):
        runs = [
            history_run(
                index,
                messages_per_second=250.0,
                medianIntervalMessagesPerSecond=1000.0,
            )
            for index in range(1, 4)
        ]

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=1000.0)],
            "2026-07-29T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(1000.0, throughput["median"])
        self.assertEqual("stable", throughput["status"])
        self.assertFalse(should_fail)

    def test_control_ratio_uses_median_interval_rate_when_present(self):
        runs = [paired_history_run(i) for i in range(1, 4)]

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(
                    messages_per_second=700.0,
                    medianIntervalMessagesPerSecond=1000.0,
                ),
                result(
                    client="Confluent",
                    messages_per_second=350.0,
                    medianIntervalMessagesPerSecond=500.0,
                ),
            ],
            "2026-07-01T02:00:00Z",
        )

        ratio = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecondControlRatio"
        )
        self.assertEqual(2.0, ratio["current"])
        self.assertEqual("stable", ratio["status"])
        self.assertFalse(should_fail)

    def test_client_specific_backlog_drain_trends_on_delivered_mean(self):
        # A candidate that appends fast but delivers slowly shows a stable
        # duration-window median while the broker-confirmed mean (which keeps
        # counting through the flush drain) collapses. The control's drain
        # ratio stays healthy, so the divergence swaps the trended value to
        # the delivered mean and the regression stays visible.
        runs = [paired_history_run(i) for i in range(1, 4)]

        evaluations, updated, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(
                    messages_per_second=400.0,
                    medianIntervalMessagesPerSecond=1000.0,
                    deliveredMessages=360_000,
                ),
                result(
                    client="Confluent",
                    messages_per_second=480.0,
                    medianIntervalMessagesPerSecond=500.0,
                    deliveredMessages=432_000,
                ),
            ],
            "2026-07-29T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecond"
            and "Dekaf" in item["scenario"]
        )
        self.assertEqual(400.0, throughput["current"])
        self.assertTrue(throughput["backlogDrainSubstituted"])
        self.assertEqual("regression", throughput["status"])
        # First adverse excursion still warns rather than fails.
        self.assertFalse(should_fail)
        observation = next(
            item for item in updated["runs"][-1]["results"]
            if item["client"] == "Dekaf"
        )
        # The trended (delivered) value is what future baselines and ratio
        # history must see; the inflated interval median is deliberately not
        # persisted for substituted runs.
        self.assertEqual(400.0, observation["messagesPerSecond"])
        self.assertNotIn("medianIntervalMessagesPerSecond", observation)
        self.assertTrue(observation["backlogDrainSubstituted"])

    def test_persistent_backlog_does_not_ratchet_baseline(self):
        # A steady-state backlog (accepted 2000, delivered 1000, every run)
        # must stay "stable" forever: the substituted delivered rate is what
        # gets persisted, so the baseline cannot drift toward the inflated
        # interval median and later classify the unchanged delivered rate as
        # a regression.
        history = {"version": 1, "runs": [paired_history_run(i) for i in range(1, 4)]}
        current = [
            result(
                messages_per_second=1000.0,
                medianIntervalMessagesPerSecond=2000.0,
                deliveredMessages=900_000,
            ),
            result(
                client="Confluent",
                messages_per_second=500.0,
                medianIntervalMessagesPerSecond=500.0,
                deliveredMessages=450_000,
            ),
        ]

        for round_index in range(5):
            evaluations, history, should_fail = evaluate_and_update(
                history,
                current,
                f"2026-07-{10 + round_index:02d}T02:00:00Z",
            )
            throughput = next(
                item for item in evaluations
                if item["metric"] == "messagesPerSecond"
                and "Dekaf" in item["scenario"]
            )
            self.assertTrue(throughput["backlogDrainSubstituted"])
            self.assertEqual(1000.0, throughput["current"])
            self.assertEqual("stable", throughput["status"], f"round {round_index}")
            self.assertFalse(should_fail, f"round {round_index}")

    def test_order_balanced_backlog_detected_inside_aggregate(self):
        # In order-balanced lanes the aggregate is the only trended result, so
        # backlog detection must run per ordered sample before aggregation: a
        # client-specific backlog in one order (median 2449, delivered 1000,
        # healthy same-order control) must pull the aggregate down to
        # geomean(1000, 2449) and flag the substitution, not vanish into a
        # geomean of interval medians.
        runs = [paired_history_run(i, 2449.0, 1414.0) for i in range(1, 4)]

        def ordered(order, client, mean, median, delivered):
            return result(
                client=client,
                messages_per_second=mean,
                medianIntervalMessagesPerSecond=median,
                deliveredMessages=delivered,
                pairedClientOrder=order,
                pairedSampleCount=2,
            )

        samples = [
            ordered("dekaf-first", "Dekaf", 1000.0, 2449.0, 900_000),
            ordered("dekaf-first", "Confluent", 1400.0, 1414.0, 1_260_000),
            ordered("confluent-first", "Dekaf", 2449.0, 2449.0, 2_204_100),
            ordered("confluent-first", "Confluent", 1400.0, 1414.0, 1_260_000),
        ]

        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            samples,
            "2026-07-29T02:00:00Z",
        )

        dekaf = client_metric(evaluations, "messagesPerSecond", "Dekaf")
        self.assertTrue(dekaf["backlogDrainSubstituted"])
        self.assertAlmostEqual((1000.0 * 2449.0) ** 0.5, dekaf["current"])
        self.assertEqual("regression", dekaf["status"])
        observation = next(
            item for item in updated["runs"][-1]["results"]
            if item["client"] == "Dekaf" and item.get("orderBalancedAggregate")
        )
        self.assertAlmostEqual((1000.0 * 2449.0) ** 0.5, observation["messagesPerSecond"])
        self.assertTrue(observation["backlogDrainSubstituted"])
        self.assertNotIn("medianIntervalMessagesPerSecond", observation)

    def test_result_without_delivered_messages_keeps_median_trending(self):
        # Consumer lanes (and old producer result files) carry no
        # broker-confirmed deliveredMessages: their effective rate is just the
        # client-side whole-run average, so a mean/median divergence there is
        # a boundary-stall artifact, never a flush backlog — no substitution.
        runs = [paired_history_run(i) for i in range(1, 4)]

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(
                    messages_per_second=400.0,
                    medianIntervalMessagesPerSecond=1000.0,
                ),
                result(
                    client="Confluent",
                    messages_per_second=480.0,
                    medianIntervalMessagesPerSecond=500.0,
                ),
            ],
            "2026-07-29T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecond"
            and "Dekaf" in item["scenario"]
        )
        self.assertEqual(1000.0, throughput["current"])
        self.assertFalse(throughput["backlogDrainSubstituted"])
        self.assertEqual("stable", throughput["status"])
        self.assertFalse(should_fail)

    def test_shared_stall_with_control_keeps_median_trending(self):
        # Both clients drained to the same ~74% delivered/median ratio (the
        # #2467 signature of a shared environment stall): no substitution,
        # the steady median stays the trended value.
        runs = [paired_history_run(i) for i in range(1, 4)]

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [
                result(
                    messages_per_second=740.0,
                    medianIntervalMessagesPerSecond=1000.0,
                ),
                result(
                    client="Confluent",
                    messages_per_second=370.0,
                    medianIntervalMessagesPerSecond=500.0,
                ),
            ],
            "2026-07-29T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations
            if item["metric"] == "messagesPerSecond"
            and "Dekaf" in item["scenario"]
        )
        self.assertEqual(1000.0, throughput["current"])
        self.assertFalse(throughput["backlogDrainSubstituted"])
        self.assertEqual("stable", throughput["status"])
        self.assertFalse(should_fail)

    def test_warned_run_does_not_widen_next_baseline(self):
        runs = [
            history_run(1, messages_per_second=950.0),
            history_run(2, messages_per_second=1000.0),
            history_run(3, messages_per_second=1050.0),
            history_run(
                4,
                messages_per_second=890.0,
                messagesPerSecondTrend="regression",
            ),
        ]

        evaluations, _, should_fail = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=890.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(3, throughput["baselineCount"])
        self.assertEqual(1000.0, throughput["median"])
        self.assertEqual(900.0, throughput["lower"])
        self.assertEqual(1100.0, throughput["upper"])
        self.assertEqual("regression", throughput["status"])
        self.assertTrue(throughput["repeatedRegression"])
        self.assertTrue(should_fail)

    def test_regression_streak_does_not_evict_clean_baseline(self):
        runs = [
            history_run(1, messages_per_second=950.0),
            history_run(2, messages_per_second=1000.0),
            history_run(3, messages_per_second=1050.0),
        ]
        runs.extend(
            history_run(
                index,
                messages_per_second=890.0,
                messagesPerSecondTrend="regression",
            )
            for index in range(4, 12)
        )

        _, updated, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=890.0)],
            "2026-07-01T02:00:00Z",
        )
        evaluations, _, should_fail = evaluate_and_update(
            updated,
            [result(messages_per_second=890.0)],
            "2026-07-08T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(3, throughput["baselineCount"])
        self.assertEqual("regression", throughput["status"])
        self.assertTrue(throughput["repeatedRegression"])
        self.assertTrue(should_fail)

    def test_improvement_is_flagged_but_never_fails(self):
        history = {"version": 1, "runs": [history_run(i) for i in range(1, 4)]}

        evaluations, _, should_fail = evaluate_and_update(
            history,
            [result(messages_per_second=1300.0, cpu_micros_per_message=1.0)],
            "2026-07-01T02:00:00Z",
        )

        self.assertFalse(should_fail)
        self.assertEqual({"improvement"}, {item["status"] for item in evaluations})

    def test_zero_mad_uses_relative_noise_floor(self):
        history = {"version": 1, "runs": [history_run(i) for i in range(1, 4)]}

        evaluations, _, should_fail = evaluate_and_update(
            history,
            [result(messages_per_second=995.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(0.0, throughput["mad"])
        self.assertEqual(990.0, throughput["lower"])
        self.assertEqual(1010.0, throughput["upper"])
        self.assertEqual("stable", throughput["status"])
        self.assertFalse(should_fail)

    def test_different_configuration_does_not_supply_baseline(self):
        history = {"version": 1, "runs": [history_run(i) for i in range(1, 4)]}

        evaluations, _, should_fail = evaluate_and_update(
            history,
            [result(messages_per_second=100.0, messageSizeBytes=4096)],
            "2026-07-01T02:00:00Z",
        )

        self.assertFalse(should_fail)
        self.assertEqual({"insufficient-history"}, {item["status"] for item in evaluations})

    def test_consumer_seed_batch_size_preserves_legacy_baseline_and_separates_new_shapes(self):
        history = {
            "version": 1,
            "runs": [history_run(i, scenario="consumer") for i in range(1, 4)],
        }

        legacy_evaluations, _, _ = evaluate_and_update(
            history,
            [result(scenario="consumer", consumerSeedBatchSizeBytes=16_384)],
            "2026-07-01T02:00:00Z",
        )
        large_batch_evaluations, _, _ = evaluate_and_update(
            history,
            [result(scenario="consumer", consumerSeedBatchSizeBytes=1_048_576)],
            "2026-07-01T02:00:00Z",
        )

        self.assertNotEqual(
            {"insufficient-history"},
            {item["status"] for item in legacy_evaluations},
        )
        self.assertEqual(
            {"insufficient-history"},
            {item["status"] for item in large_batch_evaluations},
        )

    def test_consumer_connection_count_separates_new_performance_profile(self):
        history = {
            "version": 1,
            "runs": [history_run(i, scenario="consumer-batch") for i in range(1, 4)],
        }

        legacy_evaluations, _, _ = evaluate_and_update(
            history,
            [result(scenario="consumer-batch", consumerConnectionsPerBroker=2)],
            "2026-07-01T02:00:00Z",
        )
        three_connection_evaluations, updated, _ = evaluate_and_update(
            history,
            [result(scenario="consumer-batch", consumerConnectionsPerBroker=3)],
            "2026-07-01T02:00:00Z",
        )

        self.assertNotEqual(
            {"insufficient-history"},
            {item["status"] for item in legacy_evaluations},
        )
        self.assertEqual(
            {"insufficient-history"},
            {item["status"] for item in three_connection_evaluations},
        )
        self.assertEqual(
            3,
            updated["runs"][-1]["results"][0]["consumerConnectionsPerBroker"],
        )

    def test_different_roundtrip_bound_does_not_supply_baseline(self):
        history = {
            "version": 1,
            "runs": [
                history_run(
                    i,
                    scenario="producer-roundtrip",
                    roundTripMessages=250_000,
                )
                for i in range(1, 4)
            ],
        }

        evaluations, updated, should_fail = evaluate_and_update(
            history,
            [result(
                messages_per_second=100.0,
                scenario="producer-roundtrip",
                roundTripValidation={"expectedMessages": 1_000},
            )],
            "2026-07-01T02:00:00Z",
        )

        self.assertFalse(should_fail)
        self.assertEqual({"insufficient-history"}, {item["status"] for item in evaluations})
        self.assertEqual(1_000, updated["runs"][-1]["results"][0]["roundTripMessages"])

    def test_history_is_bounded_and_same_run_is_replaced(self):
        runs = [history_run(i) for i in range(1, HISTORY_LIMIT + 1)]
        duplicate_timestamp = runs[-1]["runStartedAtUtc"]

        _, updated, _ = evaluate_and_update(
            {"version": 1, "runs": runs},
            [result(messages_per_second=1100.0)],
            duplicate_timestamp,
        )

        self.assertEqual(HISTORY_LIMIT, len(updated["runs"]))
        self.assertEqual(1, sum(run["runStartedAtUtc"] == duplicate_timestamp for run in updated["runs"]))
        self.assertEqual(1100.0, updated["runs"][-1]["results"][0]["messagesPerSecond"])

    def test_history_limit_is_applied_per_configuration(self):
        scheduled_runs = [history_run(i) for i in range(1, HISTORY_LIMIT + 1)]
        ad_hoc_runs = [
            history_run(i, durationMinutes=60)
            for i in range(HISTORY_LIMIT + 1, (HISTORY_LIMIT * 2) + 1)
        ]

        evaluations, updated, _ = evaluate_and_update(
            {"version": 1, "runs": scheduled_runs + ad_hoc_runs},
            [result(messages_per_second=1000.0)],
            "2026-07-01T02:00:00Z",
        )

        throughput = next(
            item for item in evaluations if item["metric"] == "messagesPerSecond"
        )
        self.assertEqual(HISTORY_LIMIT, throughput["baselineCount"])

        retained_durations = [
            observation["durationMinutes"]
            for run in updated["runs"]
            for observation in run["results"]
        ]
        self.assertEqual(HISTORY_LIMIT, retained_durations.count(15))
        self.assertEqual(HISTORY_LIMIT, retained_durations.count(60))

    def test_cli_reports_repeated_regression_without_hiding_updated_history(self):
        runs = [history_run(i) for i in range(1, 4)]
        runs.append(history_run(
            4,
            messages_per_second=700.0,
            messagesPerSecondTrend="regression",
        ))
        run_started_at = "2026-07-01T02:00:00Z"

        with tempfile.TemporaryDirectory() as directory:
            directory = Path(directory)
            results_path = directory / "results.json"
            history_path = directory / "history.json"
            output_path = directory / "updated-history.json"
            github_output_path = directory / "github-output.txt"
            results_path.write_text(json.dumps({
                "runStartedAtUtc": run_started_at,
                "results": [result(messages_per_second=650.0)],
            }), encoding="utf-8")
            history_path.write_text(json.dumps({
                "version": 1,
                "runs": runs,
            }), encoding="utf-8")

            with redirect_stdout(StringIO()):
                exit_code = main([
                    "--results", str(results_path),
                    "--history", str(history_path),
                    "--output", str(output_path),
                    "--github-output", str(github_output_path),
                ])

            self.assertEqual(0, exit_code)
            self.assertEqual(
                "should_fail=true\n",
                github_output_path.read_text(encoding="utf-8"),
            )
            updated = json.loads(output_path.read_text(encoding="utf-8"))
            self.assertEqual(run_started_at, updated["runs"][-1]["runStartedAtUtc"])
            self.assertEqual(
                "regression",
                updated["runs"][-1]["results"][0]["messagesPerSecondTrend"],
            )

    def test_cli_does_not_report_processing_error_as_regression(self):
        with tempfile.TemporaryDirectory() as directory:
            directory = Path(directory)
            results_path = directory / "results.json"
            history_path = directory / "history.json"
            output_path = directory / "updated-history.json"
            github_output_path = directory / "github-output.txt"
            results_path.write_text(json.dumps({
                "runStartedAtUtc": "2026-07-01T02:00:00Z",
                "results": [result()],
            }), encoding="utf-8")
            history_path.write_text(json.dumps({
                "version": 999,
                "runs": [],
            }), encoding="utf-8")

            with self.assertRaisesRegex(ValueError, "Unsupported stress history version"):
                main([
                    "--results", str(results_path),
                    "--history", str(history_path),
                    "--output", str(output_path),
                    "--github-output", str(github_output_path),
                ])

            self.assertFalse(github_output_path.exists())

    def test_workflow_creates_merged_results_before_searching_for_results(self):
        workflow = stress_workflow_text()
        step = workflow[
            workflow.index("      - name: Detect Performance Trends"):
            workflow.index("      - name: Upload Merged Results")
        ]

        create_directory = step.index("mkdir -p merged-results")
        find_result = step.index("result_file=$(find merged-results")
        self.assertLess(create_directory, find_result)

    def test_workflow_regression_gate_consumes_all_failure_kinds(self):
        workflow = stress_workflow_text()

        self.assertIn(
            "regression_failure: ${{ steps.stress-trends.outputs.should_fail }}",
            workflow,
        )
        self.assertIn(
            "needs.generate-summary.outputs.regression_failure == 'true'",
            workflow,
        )

    def test_workflow_manual_full_run_is_explicit_and_preserves_defaults(self):
        workflow = stress_workflow_text()

        full_run_input = workflow[
            workflow.index("      full_run:"):workflow.index("      baseline_sha:")
        ]
        self.assertIn("type: boolean", full_run_input)
        self.assertIn("default: false", full_run_input)

        dispatch_shape_input = workflow[
            workflow.index("      dispatch_shape:"):workflow.index("      full_run:")
        ]
        self.assertIn("default: cheap", dispatch_shape_input)

        selector = workflow[
            workflow.index("      - name: Select lanes for this run"):
            workflow.index("  # Run each scenario in parallel.")
        ]
        self.assertIn(
            'if [ "$EVENT_NAME" = "workflow_dispatch" ] && [ "$FULL_RUN" = "true" ]',
            selector,
        )
        self.assertIn('[ "$GITHUB_REF" != "refs/heads/main" ]', selector)
        self.assertIn('full_run=true\n            lane="all"', selector)
        self.assertIn(
            'if [ "$EVENT_NAME" = "workflow_dispatch" ] && [ "$full_run" != "true" ]; then\n'
            '            client="dekaf"',
            selector,
        )
        self.assertIn('if [ "$full_run" = "true" ]; then\n            shape=""', selector)
        self.assertIn('def drop_adaptive: .run_adaptive = false;', selector)
        self.assertIn('if $shape == "cheap" then drop_3conn | drop_adaptive else . end', selector)
        self.assertIn('if $shape == "cheap-with-3conn" then drop_adaptive else . end', selector)
        self.assertIn('"${{ matrix.run_adaptive }}" = "true"', workflow)
        self.assertEqual(4, workflow.count('"run_adaptive": true'))
        self.assertIn(
            '[ "$full_run" = "true" ] && [ "$CONSUMER_FETCH_DIAGNOSTICS" = "true" ]',
            selector,
        )
        self.assertIn(
            '[ "$full_run" = "true" ] && [ "$ADAPTIVE_CONNECTIONS" = "true" ]',
            selector,
        )
        self.assertIn(
            '[ -n "$BASELINE_SHA" ] && [ "$ADAPTIVE_CONNECTIONS" = "true" ]',
            selector,
        )
        self.assertIn(
            'ADAPTIVE_CONNECTIONS: ${{ github.event.inputs.adaptive_connections }}',
            workflow,
        )
        self.assertIn('echo "full_run=$full_run"', selector)
        self.assertIn(
            "github.event.inputs.full_run == 'true' && 'all-full'",
            workflow,
        )

    def test_workflow_lane_options_match_selectable_lanes(self):
        # The workflow_dispatch 'lane' choice list and the lanes.json matrix in
        # the select-lanes job are maintained by hand in two places; an option
        # without a lane dispatches a run that fails, and a lane without an
        # option cannot be dispatched individually.
        workflow = stress_workflow_text()

        heredoc = re.search(
            r"cat > lanes\.json << 'EOF'\n(?P<body>.*?)\n\s*EOF\n",
            workflow,
            re.DOTALL,
        )
        self.assertIsNotNone(heredoc)
        lanes = json.loads(heredoc.group("body"))
        lane_ids = [lane["lane"] for lane in lanes]
        self.assertEqual(len(lane_ids), len(set(lane_ids)))

        options_block = workflow[
            workflow.index("        options:"):workflow.index("      duration_minutes:")
        ]
        options = re.findall(r"^\s+- (\S+)$", options_block, re.MULTILINE)
        self.assertEqual(options, lane_ids + ["all"])

    def test_hosted_share_requires_explicit_selection_without_expanding_full_runs(self):
        workflow = stress_workflow_text()
        heredoc = re.search(r"cat > lanes\.json << 'EOF'\n(?P<body>.*?)\n\s*EOF\n", workflow, re.DOTALL)
        lanes = json.loads(heredoc.group("body"))
        regular = [lane for lane in lanes if not lane.get("manual_only", False)]
        manual = [lane for lane in lanes if lane.get("manual_only", False)]
        self.assertEqual(12, len(regular))
        self.assertEqual(["consumer-keyed-1b", "hosted-share-1b", "hosted-share-telemetry-1b", "outbox-1b", "consumer-follower-recovery-3b"], [lane["lane"] for lane in manual])
        self.assertEqual("dekaf", manual[0]["client"])
        self.assertIn('select(($lane == "all" and .manual_only != true) or .lane == $lane)', workflow)
        self.assertIn('consumer-raw-batch-1b|hosted-share-1b|hosted-share-telemetry-1b|outbox-1b|consumer-follower-recovery-3b) ;;', workflow)

    def test_history_merge_uses_admin_token(self):
        workflow = stress_workflow_text()
        step = workflow[
            workflow.index("      - name: Auto-merge Pull Request"):
            workflow.index("  regression-gate:")
        ]

        self.assertIn("GH_TOKEN: ${{ secrets.BENCHMARK_MERGE_TOKEN }}", step)
        self.assertIn(
            'gh pr merge "$PR_NUMBER" --squash --delete-branch --admin',
            step,
        )


if __name__ == "__main__":
    unittest.main()
