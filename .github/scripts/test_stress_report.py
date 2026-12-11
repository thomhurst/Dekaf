import unittest

from stress_report import (
    format_admission_block_histogram,
    format_at_a_glance,
    format_budget_probe_timeline,
    format_consumer_fetch_timeline,
    format_roundtrip_validation_table,
    format_connection_scale_timeline,
    format_producer_request_diagnostics,
    format_producer_budget_timeline,
    format_throughput_table,
    generate_docs_page,
    generate_docs_tables,
    generate_scenario_tables,
    intra_run_throughput,
    median_interval_rate,
    paired_latency_thresholds,
    results_with_run_metadata,
)


def stress_result(client, effective_rate, median_rate=None, is_message_bounded=False):
    result = {
        "client": client,
        "durationMinutes": 15,
        "messageSizeBytes": 1000,
        "effectiveMessagesPerSecond": effective_rate,
        "effectiveMegabytesPerSecond": effective_rate * 1000 / (1024 * 1024),
        "isMessageBounded": is_message_bounded,
        "throughput": {
            "averageMessagesPerSecond": effective_rate,
            "averageMegabytesPerSecond": effective_rate * 1000 / (1024 * 1024),
            "totalErrors": 0,
            "totalMessages": 1000,
            "elapsedSeconds": 1,
            "messagesPerSecondSamples": [],
        },
    }

    if median_rate is not None:
        result["medianIntervalMessagesPerSecond"] = median_rate

    return result


class StressReportTests(unittest.TestCase):
    def test_result_envelope_propagates_paired_sample_metadata(self):
        envelope = {
            "pairedClientOrder": "dekaf-first",
            "pairedSampleIndex": 1,
            "pairedSampleCount": 2,
            "hostCpuModel": "AMD EPYC 9454P 48-Core Processor",
            "hostL3CacheSize": "32768K",
            "results": [stress_result("Dekaf", effective_rate=1400)],
        }

        results = results_with_run_metadata(envelope)

        self.assertEqual("AMD EPYC 9454P 48-Core Processor", results[0]["hostCpuModel"])
        self.assertEqual("32768K", results[0]["hostL3CacheSize"])
        self.assertEqual("dekaf-first", results[0]["pairedClientOrder"])
        self.assertEqual(1, results[0]["pairedSampleIndex"])
        self.assertEqual(2, results[0]["pairedSampleCount"])

    def test_result_envelope_propagates_lane_job(self):
        envelope = {
            "laneJob": "variants",
            "results": [stress_result("Dekaf (3conn)", effective_rate=1400)],
        }

        self.assertEqual("variants", results_with_run_metadata(envelope)[0]["laneJob"])

    def test_producer_request_diagnostics_surface_per_broker_fragmentation(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value["producerDeliveryDiagnostics"] = {
            "brokerProduceRequests": [{
                "brokerId": 1,
                "requestCount": 2500,
                "requestsPerSecond": 500,
                "averageRequestBytes": 262144,
            }]
        }

        report = "\n".join(format_producer_request_diagnostics([value], "Producer"))

        self.assertIn("Producer Request Diagnostics - Producer", report)
        self.assertIn("| Dekaf | 1 | 2,500 | 500.00 | 256.00 KB |", report)
    def test_consumer_fetch_timeline_surfaces_published_diagnostics(self):
        value = stress_result("Dekaf", effective_rate=2500)
        value["scenario"] = "consumer"
        value["throughput"]["intervalSamples"] = [{
            "capturedAtUtc": "2026-07-13T10:01:00+00:00",
            "elapsedSeconds": 60,
            "messagesPerSecond": 2500,
        }]
        value["consumerFetchDiagnostics"] = {
            "samples": [{
                "capturedAtUtc": "2026-07-13T10:01:00+00:00",
                "intervalSeconds": 60,
                "fetchRequestsPerSecond": 2,
                "bytesPerFetch": 524288,
                "averageFetchRttMs": 7.5,
                "pendingFetchDepth": 2,
                "prefetchBufferDepth": 3,
                "prefetchDepth": 5,
                "prefetchedBytes": 8388608,
            }],
            "connectionReapEvents": [{
                "occurredAtUtc": "2026-07-13T10:00:55+00:00",
            }],
        }

        report = "\n".join(format_consumer_fetch_timeline([value], "Consumer"))
        published_report = "\n".join(generate_scenario_tables([value]))

        self.assertIn("Consumer Fetch Timeline - Consumer", report)
        self.assertIn("512.00 KB", report)
        self.assertIn("7.50ms", report)
        self.assertIn("2 / 3 / 5", report)
        self.assertIn("8.00 MB", report)
        self.assertIn("1 reap", report)
        self.assertIn("60s / 2,500 msg/s", report)
        self.assertIn("Consumer Fetch Timeline - Consumer", published_report)

    def test_connection_scale_timeline_correlates_nearest_throughput_sample(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value["throughput"]["intervalSamples"] = [
            {
                "capturedAtUtc": "2026-07-12T02:20:40+00:00",
                "elapsedSeconds": 10.0,
                "messagesPerSecond": 1000.0,
            },
            {
                "capturedAtUtc": "2026-07-12T02:20:50+00:00",
                "elapsedSeconds": 20.0,
                "messagesPerSecond": 2000.0,
            },
        ]
        value["producerDeliveryDiagnostics"] = {
            "connectionScaleEvents": [{
                "occurredAtUtc": "2026-07-12T02:20:47+00:00",
                "brokerId": 1,
                "oldConnectionCount": 1,
                "newConnectionCount": 2,
                "bufferUtilization": 0.75,
                "bufferPressureDelta": 120,
                "sendLoopPressureDelta": 150,
            }]
        }

        report = "\n".join(format_connection_scale_timeline([value], "Producer"))

        self.assertIn("1→2", report)
        self.assertIn("20.0s / 2,000 msg/s", report)
        self.assertIn("120/150", report)

    def test_producer_budget_timeline_surfaces_probe_outcomes(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value["throughput"]["intervalSamples"] = [{
            "capturedAtUtc": "2026-07-12T02:20:50+00:00",
            "elapsedSeconds": 20.0,
            "messagesPerSecond": 2000.0,
        }]
        value["producerDeliveryDiagnostics"] = {
            "brokerBudgetSamples": [{
                "capturedAtUtc": "2026-07-12T02:20:49+00:00",
                "brokerId": 1,
                "budgetBytes": 8 * 1024 * 1024,
                "unackedBytes": 6 * 1024 * 1024,
                "maxRateBytesPerSec": 750_000_000,
                "capacityProbeSuccessCount": 3,
                "capacityProbeFailureCount": 2,
                "admissionBlockCount": 12,
            }]
        }

        report = "\n".join(format_producer_budget_timeline([value], "Producer"))

        self.assertIn("8.0 MiB", report)
        self.assertIn("750.0 MB/s", report)
        self.assertIn("3/2", report)
        self.assertIn("20.0s / 2,000 msg/s", report)

    def test_probe_and_admission_diagnostics_are_reported(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value["producerDeliveryDiagnostics"] = {
            "budgetProbeEvents": [{
                "occurredAtUtc": "2026-07-12T02:20:46+00:00",
                "brokerId": 2,
                "probeType": "min-rtt",
                "outcome": "succeeded",
                "durationMilliseconds": 51,
                "budgetBytes": 4 * 1024 * 1024,
                "unackedBytes": 3 * 1024 * 1024,
            }],
            "brokerBudgets": [{
                "brokerId": 2,
                "admissionBlockMicrosLog2Histogram": [0] * 12 + [3] + [0] * 11,
            }],
        }

        probe_report = "\n".join(format_budget_probe_timeline([value], "Producer"))
        admission_report = "\n".join(format_admission_block_histogram([value], "Producer"))

        self.assertIn("min-rtt", probe_report)
        self.assertIn("succeeded", probe_report)
        self.assertIn("51ms", probe_report)
        self.assertIn("4.096–8.192ms", admission_report)
        self.assertIn("| 3 |", admission_report)

    def test_scenario_tables_surface_latency_outlier_diagnostics(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value["scenario"] = "producer"
        value["throughput"]["intervalSamples"] = [
            {
                "capturedAtUtc": "2026-07-12T02:20:42+00:00",
                "elapsedSeconds": 2.0,
                "messagesPerSecond": 1400.0,
                "gen2Collections": 0,
                "gcPauseDurationMs": 0,
            },
            {
                "capturedAtUtc": "2026-07-12T02:20:46+00:00",
                "elapsedSeconds": 6.0,
                "messagesPerSecond": 1300.0,
                "gen2Collections": 1,
                "gcPauseDurationMs": 12.5,
            },
        ]
        value["latency"] = {
            "droppedOutlierSamples": 2,
            "outlierSamples": [{
                "messageIndex": 42,
                "startedAtUtc": "2026-07-12T02:20:44+00:00",
                "completedAtUtc": "2026-07-12T02:20:46+00:00",
                "latencyUs": 2_000_000,
            }],
        }

        report = "\n".join(generate_scenario_tables([value]))

        self.assertIn("Delivery Latency Outliers", report)
        self.assertIn("| Dekaf | 42 |", report)
        self.assertIn("GC pause", report)
        self.assertIn("Gen2 +1 / pause +12.5ms", report)
        self.assertIn("2 additional latency outlier sample(s)", report)

    def test_latency_outlier_correlates_overlapping_budget_probe_window(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value["scenario"] = "producer"
        value["latency"] = {
            "outlierSamples": [{
                "messageIndex": 42,
                "startedAtUtc": "2026-07-12T02:20:44+00:00",
                "completedAtUtc": "2026-07-12T02:20:46+00:00",
                "latencyUs": 2_000_000,
            }],
        }
        value["producerDeliveryDiagnostics"] = {
            "budgetProbeEvents": [{
                "occurredAtUtc": "2026-07-12T02:20:46+00:00",
                "brokerId": 2,
                "probeType": "min-rtt",
                "outcome": "succeeded",
                "durationMilliseconds": 2_000,
            }],
        }

        report = "\n".join(generate_scenario_tables([value]))

        self.assertIn("Probe overlap is temporal correlation only", report)
        self.assertIn("2:min-rtt/succeeded", report)

    def test_admission_block_histogram_derives_top_bucket_from_data(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value["producerDeliveryDiagnostics"] = {
            "brokerBudgets": [{
                "brokerId": 2,
                "admissionBlockMicrosLog2Histogram": [0, 0, 0, 3],
            }],
        }

        report = "\n".join(format_admission_block_histogram([value], "Producer"))

        self.assertIn("≥0.008ms", report)
        self.assertNotIn("0.008–0.016ms", report)

    def test_paired_latency_thresholds_flag_high_p99(self):
        confluent = stress_result("Confluent", effective_rate=1000)
        confluent.update({
            "scenario": "producer-acks-all",
            "brokerCount": 3,
            "latency": {"p50Us": 7_250, "p99Us": 39_550},
        })
        dekaf = stress_result("Dekaf", effective_rate=1400)
        dekaf.update({
            "scenario": "producer-acks-all",
            "brokerCount": 3,
            "latency": {"p50Us": 48_850, "p99Us": 3_019_550},
        })

        evaluations = paired_latency_thresholds([confluent, dekaf])

        self.assertEqual(2, len(evaluations))
        by_metric = {item["metric"]: item for item in evaluations}
        self.assertTrue(by_metric["latencyP50Ratio"]["thresholdBreach"])
        self.assertTrue(by_metric["latencyP99Ratio"]["thresholdBreach"])
        self.assertAlmostEqual(
            3_019_550 / 39_550,
            by_metric["latencyP99Ratio"]["current"],
        )

    def test_paired_latency_thresholds_ignore_unpaired_and_confluent_results(self):
        unpaired = stress_result("Dekaf", effective_rate=1400)
        unpaired["latency"] = {"p50Us": 50_000, "p99Us": 3_000_000}

        self.assertEqual([], paired_latency_thresholds([unpaired]))

    def test_paired_latency_thresholds_enforce_absolute_p95_target(self):
        dekaf = stress_result("Dekaf", effective_rate=1400)
        dekaf.update({
            "latency": {"p50Us": 5_000, "p95Us": 31_000, "p99Us": 40_000},
            "deliveryLatencyTargetMs": 10,
        })

        evaluations = paired_latency_thresholds([dekaf])

        self.assertEqual(1, len(evaluations))
        evaluation = evaluations[0]
        self.assertEqual("latencyP95TargetRatio", evaluation["metric"])
        self.assertEqual(
            "Delivery latency p95 / target (product bar)", evaluation["metricLabel"]
        )
        self.assertAlmostEqual(3.1, evaluation["current"])
        self.assertEqual(3.0, evaluation["upper"])
        self.assertTrue(evaluation["thresholdBreach"])
        # Product bars report; the trend band in stress_trend.py gates.
        self.assertFalse(evaluation["failureEligible"])

    def test_paired_latency_thresholds_enforce_target_without_pairing_multi_connection_results(self):
        confluent = stress_result("Confluent", effective_rate=1000)
        confluent["latency"] = {"p50Us": 10_000, "p99Us": 50_000}
        multi_connection = stress_result("Dekaf (3conn)", effective_rate=2000)
        multi_connection.update({
            "latency": {"p50Us": 50_000, "p95Us": 31_000, "p99Us": 500_000},
            "deliveryLatencyTargetMs": 10,
        })

        evaluations = paired_latency_thresholds([confluent, multi_connection])

        self.assertEqual(1, len(evaluations))
        self.assertEqual("latencyP95TargetRatio", evaluations[0]["metric"])
        self.assertTrue(evaluations[0]["thresholdBreach"])

    def test_paired_latency_thresholds_require_matching_roundtrip_bound(self):
        confluent = stress_result("Confluent", effective_rate=1000)
        confluent.update({
            "scenario": "producer-roundtrip",
            "roundTripValidation": {"expectedMessages": 250_000},
            "latency": {"p50Us": 10_000, "p99Us": 50_000},
        })
        dekaf = stress_result("Dekaf", effective_rate=1400)
        dekaf.update({
            "scenario": "producer-roundtrip",
            "roundTripValidation": {"expectedMessages": 1_000_000},
            "latency": {"p50Us": 50_000, "p99Us": 500_000},
        })

        self.assertEqual([], paired_latency_thresholds([confluent, dekaf]))

    def test_intra_run_throughput_detects_front_loaded_collapse(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value.update({
            "steadyStatePeakRatio": 0.62,
            "intraRunDriftPercent": -31.03,
            "throughputSlopePercentPerMinute": -4.2,
            "steadyStatePeakRatioThreshold": 0.85,
            "throughputSlopePercentPerMinuteThreshold": -1.0,
            "steadyStatePeakThresholdBreached": True,
            "throughputSlopeThresholdBreached": True,
            "intraRunThroughputThresholdBreached": True,
        })
        value["throughput"]["messagesPerSecondSamples"] = [1400, 1400, 1400]

        metrics = intra_run_throughput(value)

        self.assertIsNotNone(metrics)
        self.assertAlmostEqual(-31.03, metrics["driftPercent"], places=2)
        self.assertLess(metrics["steadyStatePeakRatio"], 0.85)
        self.assertLess(metrics["slopePercentPerMinute"], -1.0)
        self.assertTrue(metrics["thresholdBreached"])

    def roundtrip_result(self, client, whole_run_rate, produce_only_median):
        value = stress_result(client, effective_rate=whole_run_rate, median_rate=produce_only_median)
        value.update({
            "scenario": "producer-roundtrip-steady",
            "messageSizeBytes": 128,
            "roundTripSteadySeconds": 60,
            "roundTripPhases": {
                "producedMessages": 19_790_000,
                "produceElapsedSeconds": 8.7,
                "consumedMessages": 19_790_000,
                "consumeElapsedSeconds": 7.0,
            },
            "steadyStatePeakRatio": 0.9,
            "intraRunDriftPercent": 120.0,
            "throughputSlopePercentPerMinute": 757.39,
            "steadyStatePeakRatioThreshold": 0.85,
            "throughputSlopePercentPerMinuteThreshold": -1.0,
            "steadyStatePeakThresholdBreached": False,
            "throughputSlopeThresholdBreached": False,
            "intraRunThroughputThresholdBreached": False,
        })
        value["throughput"]["messagesPerSecondSamples"] = [produce_only_median] * 3
        return value

    def test_roundtrip_table_ranks_whole_run_rate_not_produce_only_samples(self):
        dekaf = self.roundtrip_result("Dekaf", whole_run_rate=1_260_000, produce_only_median=2_430_000)
        confluent = self.roundtrip_result("Confluent", whole_run_rate=900_000, produce_only_median=1_430_000)

        report = "\n".join(format_throughput_table([dekaf, confluent], "Round Trip", include_ratio=True))

        self.assertIsNone(intra_run_throughput(dekaf))
        self.assertIn("## Round Trip (up to 60s producer window, 128B messages)", report)
        self.assertNotIn("2,430,000", report)
        self.assertNotIn("757", report)
        dekaf_row = next(line for line in report.splitlines() if line.startswith("| Dekaf |"))
        self.assertIn("| 1,260,000 | - | - | - |", dekaf_row)
        self.assertTrue(dekaf_row.endswith("| 1.40x |"))

    def test_roundtrip_history_observation_ignores_stored_produce_only_median(self):
        observation = {
            "scenario": "producer-roundtrip-steady",
            "roundTripSteadySeconds": 60,
            "messagesPerSecond": 1_260_000,
            "medianIntervalMessagesPerSecond": 2_430_000,
        }

        self.assertIsNone(median_interval_rate(observation))

    def test_throughput_table_surfaces_drift_and_slope(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value.update({
            "steadyStatePeakRatio": 0.6,
            "intraRunDriftPercent": -35.9,
            "throughputSlopePercentPerMinute": -8.0,
            "steadyStatePeakRatioThreshold": 0.85,
            "throughputSlopePercentPerMinuteThreshold": -1.0,
            "steadyStatePeakThresholdBreached": True,
            "throughputSlopeThresholdBreached": True,
            "intraRunThroughputThresholdBreached": True,
        })

        report = "\n".join(format_throughput_table([value], "Producer Throughput"))

        self.assertIn("Drift", report)
        self.assertIn("Slope %/min", report)
        self.assertIn("-35.9%", report)

    def test_throughput_table_surfaces_request_cpu_and_standing_cores(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value.update({
            "cpuTimeSeconds": 0.2,
            "produceRequestCount": 500,
        })

        report = "\n".join(format_throughput_table([value], "Producer Throughput"))

        self.assertIn("CPU μs/request", report)
        self.assertIn("Standing cores", report)
        self.assertIn("| 200.00 | 400.00 |", report)

    def test_intra_run_throughput_accepts_stable_samples(self):
        value = stress_result("Dekaf", effective_rate=1400)
        value.update({
            "steadyStatePeakRatio": 0.99,
            "intraRunDriftPercent": 0.0,
            "throughputSlopePercentPerMinute": 0.0,
            "steadyStatePeakRatioThreshold": 0.85,
            "throughputSlopePercentPerMinuteThreshold": -1.0,
            "steadyStatePeakThresholdBreached": False,
            "throughputSlopeThresholdBreached": False,
            "intraRunThroughputThresholdBreached": False,
        })

        metrics = intra_run_throughput(value)

        self.assertIsNotNone(metrics)
        self.assertFalse(metrics["thresholdBreached"])

    def test_throughput_table_orders_and_ratios_by_median_when_available(self):
        lines = format_throughput_table(
            [
                stress_result("Dekaf", effective_rate=2000, median_rate=900),
                stress_result("Confluent", effective_rate=1000, median_rate=1200),
            ],
            "Producer Throughput",
            include_ratio=True,
        )

        rows = [line for line in lines if line.startswith("| Dekaf") or line.startswith("| Confluent")]

        self.assertTrue(rows[0].startswith("| Confluent"))
        self.assertTrue(rows[1].startswith("| Dekaf"))
        self.assertIn("Comparison Ratio", "\n".join(lines))
        self.assertIn("| 0.75x |", rows[1])

    def test_throughput_table_names_hosts_when_rows_ran_on_different_cpus(self):
        paired = stress_result("Dekaf", effective_rate=1600000, median_rate=1630000)
        paired.update(hostCpuModel="AMD EPYC 9454P 48-Core Processor", hostL3CacheSize="32768K")
        confluent = stress_result("Confluent", effective_rate=520000, median_rate=522000)
        confluent.update(hostCpuModel="AMD EPYC 9454P 48-Core Processor", hostL3CacheSize="32768K")
        variant = stress_result("Dekaf (3conn)", effective_rate=1090000, median_rate=1090000)
        variant.update(hostCpuModel="AMD Ryzen 9 7950X3D 16-Core Processor", hostL3CacheSize="32768K", laneJob="variants")

        lines = format_throughput_table([paired, confluent, variant], "Producer Throughput", include_ratio=True)
        report = "\n".join(lines)
        rows = {line.split(" | ")[0]: line for line in lines if line.startswith("| Dekaf") or line.startswith("| Confluent")}

        self.assertIn("| Comparison Ratio | Host CPU |", report)
        self.assertTrue(rows["| Dekaf (3conn)"].endswith("| AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |"))
        self.assertTrue(rows["| Confluent"].endswith("| AMD EPYC 9454P 48-Core Processor (L3 32768K) |"))
        self.assertIn("ran on different host CPUs", report)
        self.assertNotIn("do not fully record their host CPU", report)
        self.assertIn("| 3.12x |", rows["| Dekaf"])
        self.assertIn("| - | AMD Ryzen", rows["| Dekaf (3conn)"])

    def test_variant_rows_compare_with_their_own_jobs_confluent_control(self):
        paired_confluent = stress_result("Confluent", effective_rate=500000, median_rate=500000)
        paired_dekaf = stress_result("Dekaf", effective_rate=1500000, median_rate=1500000)
        control = stress_result("Confluent (variants control)", effective_rate=1000000, median_rate=1000000)
        variant = stress_result("Dekaf (3conn)", effective_rate=1200000, median_rate=1200000)
        for value in (control, variant):
            value["laneJob"] = "variants"

        lines = format_throughput_table([paired_confluent, paired_dekaf, control, variant], "Producer Throughput",
                                        include_ratio=True)
        rows = {line.split(" | ")[0]: line for line in lines if line.startswith("| ")}

        self.assertIn("| 3.00x |", rows["| Dekaf"])
        self.assertIn("| 1.20x |", rows["| Dekaf (3conn)"])
        self.assertIn("| 1.00x |", rows["| Confluent (variants control)"])

    def test_at_a_glance_ignores_the_variants_control(self):
        paired_confluent = stress_result("Confluent", effective_rate=500000, median_rate=500000)
        paired_dekaf = stress_result("Dekaf", effective_rate=1500000, median_rate=1500000)
        control = stress_result("Confluent (variants control)", effective_rate=50000, median_rate=50000)
        control["laneJob"] = "variants"
        for value in (paired_confluent, paired_dekaf, control):
            value["scenario"] = "producer"

        report = "\n".join(format_at_a_glance([paired_confluent, paired_dekaf, control]))

        self.assertIn("3", report)
        self.assertNotIn("30", report)

    def test_throughput_table_omits_host_column_when_all_rows_share_a_cpu(self):
        values = [stress_result("Dekaf", effective_rate=2000), stress_result("Confluent", effective_rate=1000)]
        for value in values:
            value.update(hostCpuModel="AMD EPYC 9454P 48-Core Processor", hostL3CacheSize="32768K")

        report = "\n".join(format_throughput_table(values, "Producer Throughput", include_ratio=True))

        self.assertNotIn("Host CPU", report)
        self.assertNotIn("different host CPUs", report)

    def test_throughput_table_flags_a_row_without_host_among_recorded_hosts(self):
        known = stress_result("Dekaf", effective_rate=2000)
        known.update(hostCpuModel="AMD EPYC 9224 24-Core Processor", hostL3CacheSize="16384K")

        lines = format_throughput_table([known, stress_result("Confluent", effective_rate=1000)], "Producer Throughput")

        report = "\n".join(lines)
        confluent_row = next(line for line in lines if line.startswith("| Confluent"))
        self.assertTrue(confluent_row.endswith("| unknown |"))
        self.assertIn("do not fully record their host CPU", report)
        self.assertNotIn("ran on different host CPUs", report)

    def test_throughput_table_does_not_treat_an_unknown_l3_size_as_a_different_cpu(self):
        known = stress_result("Dekaf", effective_rate=2000)
        known.update(hostCpuModel="AMD EPYC 9454P 48-Core Processor", hostL3CacheSize="32768K")
        partial = stress_result("Confluent", effective_rate=1000)
        partial.update(hostCpuModel="AMD EPYC 9454P 48-Core Processor")

        lines = format_throughput_table([known, partial], "Producer Throughput", include_ratio=True)

        report = "\n".join(lines)
        confluent_row = next(line for line in lines if line.startswith("| Confluent"))
        self.assertTrue(confluent_row.endswith("| AMD EPYC 9454P 48-Core Processor (L3 unknown) |"))
        self.assertNotIn("ran on different host CPUs", report)
        self.assertIn("do not fully record their host CPU", report)

    def test_throughput_table_flags_the_same_model_with_different_l3_sizes(self):
        values = [stress_result("Dekaf", effective_rate=2000), stress_result("Confluent", effective_rate=1000)]
        values[0].update(hostCpuModel="AMD EPYC 9454P 48-Core Processor", hostL3CacheSize="32768K")
        values[1].update(hostCpuModel="AMD EPYC 9454P 48-Core Processor", hostL3CacheSize="16384K")

        report = "\n".join(format_throughput_table(values, "Producer Throughput"))

        self.assertIn("ran on different host CPUs", report)
        self.assertNotIn("do not fully record their host CPU", report)

    def test_throughput_table_falls_back_to_headline_rate_without_median(self):
        lines = format_throughput_table(
            [
                stress_result("Dekaf", effective_rate=2000),
                stress_result("Confluent", effective_rate=1000),
            ],
            "Producer Throughput",
            include_ratio=True,
        )

        rows = [line for line in lines if line.startswith("| Dekaf") or line.startswith("| Confluent")]

        self.assertTrue(rows[0].startswith("| Dekaf"))
        self.assertIn("| 2.00x |", rows[0])

    def test_throughput_table_single_client_shows_no_ratio(self):
        # Dekaf-only scenarios and single-client dispatches have no Confluent
        # baseline; a self-referential ratio would read as a Confluent comparison.
        lines = format_throughput_table(
            [
                stress_result("Dekaf", effective_rate=2000, median_rate=1800),
                stress_result("Dekaf (3conn)", effective_rate=2400, median_rate=2200),
            ],
            "Producer Throughput",
            include_ratio=True,
        )

        rows = [line for line in lines if line.startswith("| Dekaf")]

        self.assertEqual(len(rows), 2)
        for row in rows:
            self.assertTrue(row.endswith("| - |"), row)

    def test_throughput_table_aggregates_order_balanced_samples(self):
        dekaf_first = stress_result("Dekaf", effective_rate=1_440_000)
        dekaf_first["pairedClientOrder"] = "dekaf-first"
        confluent_second = stress_result("Confluent", effective_rate=1_000_000)
        confluent_second["pairedClientOrder"] = "dekaf-first"
        confluent_first = stress_result("Confluent", effective_rate=1_210_000)
        confluent_first["pairedClientOrder"] = "confluent-first"
        dekaf_second = stress_result("Dekaf", effective_rate=1_690_000)
        dekaf_second["pairedClientOrder"] = "confluent-first"
        samples = [dekaf_first, confluent_second, confluent_first, dekaf_second]
        for sample in samples:
            sample["scenario"] = "producer"

        report = "\n".join(format_throughput_table(
            samples,
            "Producer Throughput",
            include_ratio=True,
        ))

        self.assertIn("### Order-Balanced Aggregate", report)
        self.assertIn("| Dekaf | 2 | 1,560,000 |", report)
        self.assertIn("| Confluent | 2 | 1,100,000 |", report)
        self.assertIn("| 1.42x |", report)
        self.assertIn("Dekaf (dekaf-first)", report)
        self.assertIn("Dekaf (confluent-first)", report)
        self.assertIn("both `dekaf-first` and `confluent-first`", report)

        docs_report = "\n".join(generate_docs_tables(samples))
        self.assertIn("**Order-Balanced Aggregate**", docs_report)
        self.assertIn("| 1.4× faster |", docs_report)

    def test_throughput_table_suppresses_aggregate_when_any_sample_is_zero(self):
        samples = []
        for client, order, rate in (
            ("Dekaf", "dekaf-first", 0),
            ("Confluent", "dekaf-first", 1_000_000),
            ("Dekaf", "confluent-first", 1_500_000),
            ("Confluent", "confluent-first", 1_100_000),
        ):
            sample = stress_result(client, effective_rate=rate)
            sample["pairedClientOrder"] = order
            samples.append(sample)

        report = "\n".join(format_throughput_table(
            samples,
            "Producer Throughput",
            include_ratio=True,
        ))

        self.assertNotIn("### Order-Balanced Aggregate", report)
        self.assertIn("| Dekaf (dekaf-first) |", report)

    def test_throughput_table_suppresses_ratios_when_control_aggregate_is_invalid(self):
        samples = []
        for client, order, rate in (
            ("Dekaf", "dekaf-first", 1_400_000),
            ("Confluent", "dekaf-first", 0),
            ("Dekaf", "confluent-first", 1_500_000),
            ("Confluent", "confluent-first", 1_100_000),
        ):
            sample = stress_result(client, effective_rate=rate)
            sample["pairedClientOrder"] = order
            samples.append(sample)

        lines = format_throughput_table(
            samples,
            "Producer Throughput",
            include_ratio=True,
        )
        raw_rows = [
            line for line in lines
            if line.startswith("| Dekaf (") or line.startswith("| Confluent (")
        ]

        self.assertNotIn("### Order-Balanced Aggregate", "\n".join(lines))
        self.assertTrue(all(row.endswith("| - |") for row in raw_rows))

    def test_consumer_table_reports_seed_batch_size(self):
        result = stress_result("Dekaf", effective_rate=2000)
        result["consumerSeedBatchSizeBytes"] = 16_384

        lines = format_throughput_table([result], "Consumer Throughput")

        self.assertIn("16,384B seed batches", lines[0])

    def test_message_bounded_table_ignores_producer_only_median(self):
        lines = format_throughput_table(
            [
                stress_result(
                    "Dekaf",
                    effective_rate=2000,
                    median_rate=900,
                    is_message_bounded=True,
                ),
                stress_result(
                    "Confluent",
                    effective_rate=1000,
                    median_rate=1200,
                    is_message_bounded=True,
                ),
            ],
            "Producer Round-Trip",
            include_ratio=True,
        )

        rows = [line for line in lines if line.startswith("| Dekaf") or line.startswith("| Confluent")]
        dekaf_columns = [column.strip() for column in rows[0].strip("|").split("|")]

        self.assertTrue(rows[0].startswith("| Dekaf"))
        self.assertEqual("-", dekaf_columns[4])
        self.assertIn("| 2.00x |", rows[0])

    def test_transactional_scenario_reports_verification_counts(self):
        transactional = stress_result("Dekaf", effective_rate=750)
        transactional.update({
            "scenario": "producer-transactional",
            "transactionVerification": {
                "acceptedMessages": 1000,
                "committedMessages": 750,
                "abortedMessages": 250,
                "deliveredMessages": 750,
                "duplicateMessages": 0,
                "shortfallMessages": 0,
                "leakedAbortedMessages": 0,
                "unexpectedMessages": 0,
                "missingSentinelPartitions": 0,
                "isSuccessful": True,
            },
        })

        lines = generate_scenario_tables([transactional])
        report = "\n".join(lines)

        self.assertIn("Producer (Transactional EOS)", report)
        self.assertIn("Transaction Verification", report)
        self.assertIn("| Dekaf | 1,000 | 750 | 250 | 750 | 0 | 0 | 0 | 0 | 0 | PASS |", report)

    def test_roundtrip_validation_table_reports_strict_failures(self):
        result = stress_result("Dekaf", effective_rate=1000)
        result["roundTripValidation"] = {
            "expectedMessages": 100,
            "consumedMessages": 99,
            "missingMessages": 1,
            "duplicateMessages": 0,
            "corruptMessages": 0,
            "outOfOrderMessages": 0,
            "mispartitionedMessages": 0,
            "unexpectedMessages": 0,
            "timedOut": False,
            "isSuccess": False,
        }

        lines = format_roundtrip_validation_table([result])

        self.assertIn("Round-Trip Validation", "\n".join(lines))
        self.assertIn("| Dekaf | 100 | 99 | 1 |", "\n".join(lines))
        self.assertIn("| FAIL |", "\n".join(lines))

    @staticmethod
    def paired_scenario_results():
        dekaf = stress_result("Dekaf", effective_rate=1400, median_rate=1400)
        dekaf["scenario"] = "producer"
        dekaf["cpuMicrosPerMessage"] = 1.5
        confluent = stress_result("Confluent", effective_rate=1000, median_rate=1000)
        confluent["scenario"] = "producer"
        confluent["cpuMicrosPerMessage"] = 3.0
        return [dekaf, confluent]

    def test_at_a_glance_reports_plain_language_verdicts(self):
        report = "\n".join(format_at_a_glance(self.paired_scenario_results()))

        self.assertIn("## At a glance", report)
        self.assertIn(
            "| Produce — fire-and-forget | 1,400 msg/s | 1,000 msg/s | 1.4× faster | 2.0× less |",
            report,
        )

    def test_at_a_glance_reads_parity_as_on_par(self):
        results = self.paired_scenario_results()
        results[0]["medianIntervalMessagesPerSecond"] = 1020
        results[0]["cpuMicrosPerMessage"] = 2.9

        report = "\n".join(format_at_a_glance(results))

        self.assertIn("| on par | on par |", report)

    def test_at_a_glance_excludes_multi_connection_control_rows(self):
        results = self.paired_scenario_results()
        control = stress_result("Dekaf (3conn)", effective_rate=9000, median_rate=9000)
        control["scenario"] = "producer"
        results.append(control)

        report = "\n".join(format_at_a_glance(results))

        self.assertIn("| 1,400 msg/s | 1,000 msg/s |", report)
        self.assertNotIn("9,000", report)

    def test_at_a_glance_shows_dashes_without_confluent_pair(self):
        dekaf = stress_result("Dekaf", effective_rate=1400, median_rate=1400)
        dekaf["scenario"] = "producer"

        report = "\n".join(format_at_a_glance([dekaf]))

        self.assertIn("| Produce — fire-and-forget | 1,400 msg/s | — | — | — |", report)

    def test_docs_tables_collapse_full_results_and_omit_diagnostics(self):
        results = self.paired_scenario_results()
        results[0]["producerDeliveryDiagnostics"] = {
            "brokerBudgetSamples": [{
                "capturedAtUtc": "2026-08-04T16:31:27+00:00",
                "brokerId": 1,
                "budgetBytes": 1048576,
                "unackedBytes": 524288,
                "maxRateBytesPerSec": 1000000,
                "capacityProbeSuccessCount": 1,
                "capacityProbeFailureCount": 0,
                "admissionBlockCount": 10,
            }],
            "budgetProbeEvents": [{
                "occurredAtUtc": "2026-08-04T16:31:57+00:00",
                "brokerId": 1,
                "probeType": "capacity",
                "outcome": "succeeded",
                "durationMilliseconds": 15000,
                "budgetBytes": 1048576,
                "unackedBytes": 524288,
            }],
            "brokerProduceRequests": [{
                "brokerId": 1,
                "requestCount": 2500,
                "requestsPerSecond": 500,
                "averageRequestBytes": 262144,
            }],
        }
        results[0]["latency"] = {
            "outlierSamples": [{
                "messageIndex": 5,
                "startedAtUtc": "2026-08-04T16:31:27+00:00",
                "completedAtUtc": "2026-08-04T16:31:29+00:00",
                "latencyUs": 2000000,
            }],
        }

        report = "\n".join(generate_docs_tables(results))

        self.assertIn("## At a glance", report)
        self.assertIn("## Full results", report)
        self.assertIn("<details>", report)
        self.assertIn(
            "<summary>Producer (Fire-and-Forget) (15 minutes, 1000B messages)</summary>",
            report,
        )
        for diagnostic_heading in (
            "Budget Timeline",
            "Budget Probe Events",
            "Admission Block",
            "Latency Outliers",
            "Request Diagnostics",
            "Connection Scale Timeline",
        ):
            self.assertNotIn(diagnostic_heading, report)

    def test_docs_tables_keep_correctness_verdicts_visible(self):
        results = self.paired_scenario_results()
        results[0]["roundTripValidation"] = {
            "expectedMessages": 100,
            "consumedMessages": 100,
            "missingMessages": 0,
            "duplicateMessages": 0,
            "corruptMessages": 0,
            "outOfOrderMessages": 0,
            "mispartitionedMessages": 0,
            "unexpectedMessages": 0,
            "timedOut": False,
            "isSuccess": True,
        }

        report = generate_docs_tables(results)

        validation_index = report.index("### Round-Trip Validation")
        details_close_index = report.index("</details>")
        self.assertGreater(validation_index, details_close_index)

    def test_docs_tables_collapse_gc_statistics(self):
        results = self.paired_scenario_results()
        results[0]["gcStats"] = {
            "gen0Collections": 5,
            "gen1Collections": 2,
            "gen2Collections": 0,
            "allocatedBytes": 1024,
        }

        report = "\n".join(generate_docs_tables(results))

        self.assertIn("<summary>Memory & GC statistics — latest run</summary>", report)
        self.assertNotIn("## Memory", report)

    def test_docs_page_assembles_header_body_and_methodology(self):
        page = generate_docs_page(self.paired_scenario_results(), "2026-08-04 17:32 UTC")

        self.assertTrue(page.startswith("---\nsidebar_position: 14\n---"))
        self.assertIn("**Last Updated:** 2026-08-04 17:32 UTC", page)
        self.assertIn("## At a glance", page)
        self.assertIn("import ComparisonChart, {ComparisonChartGrid}", page)
        self.assertIn('title="Sustained throughput"', page)
        self.assertIn('title="CPU cost per message"', page)
        self.assertIn('better="lower"', page)
        self.assertIn("<summary>Methodology — how these numbers are produced</summary>", page)
        self.assertNotIn("## No Results Available", page)

    def test_docs_page_without_results_shows_placeholder(self):
        page = generate_docs_page([], "2026-08-04 17:32 UTC")

        self.assertIn("## No Results Available", page)
        self.assertNotIn('title="Sustained throughput"', page)
        self.assertIn("<summary>Methodology — how these numbers are produced</summary>", page)


if __name__ == "__main__":
    unittest.main()
