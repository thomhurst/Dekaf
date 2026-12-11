"""Shared utilities for stress test result reporting.

Also runnable as a script to render the user-facing docs page:
    python3 stress_report.py --results-dir <dir> --output docs/docs/stress-tests.md
"""

import argparse
import glob
import json
from collections import defaultdict
from datetime import datetime, timedelta, timezone
from math import exp, isfinite, log
from pathlib import Path
from statistics import median

SCENARIO_TITLES = {
    'producer': 'Producer (Fire-and-Forget)',
    'producer-idempotent': 'Producer (Fire-and-Forget, Idempotent)',
    'producer-acks-all': 'Producer (Acks All)',
    'producer-async': 'Producer (Async)',
    'producer-async-idempotent': 'Producer (Async, Idempotent)',
    'producer-transactional': 'Producer (Transactional EOS)',
    'producer-roundtrip-steady': 'Producer → Consumer Round-Trip Steady State',
    'consumer': 'Consumer',
    'consumer-batch': 'Consumer (Batch)',
    'consumer-raw': 'Consumer (Raw Bytes)',
    'consumer-raw-batch': 'Consumer (Raw Batch)',
    'outbox': 'EF Outbox (Active Delivery)',
    'consumer-follower-recovery': 'Consumer (Follower Recovery)',
}

# Delivery-latency product bars: reported, never gating (see paired_latency_thresholds).
LATENCY_RATIO_THRESHOLD = 2.0
LATENCY_TARGET_P95_MULTIPLIER = 3.0
MAX_TIMELINE_ROWS = 100

# Plain-language scenario labels for the user-facing docs page. Internal keys
# stay in SCENARIO_TITLES for the workflow summary and history tooling.
DOCS_SCENARIO_LABELS = {
    'producer': 'Produce — fire-and-forget',
    'producer-idempotent': 'Produce — fire-and-forget, idempotent',
    'producer-acks-all': 'Produce — acks=all',
    'producer-async': 'Produce — awaited',
    'producer-async-idempotent': 'Produce — awaited, idempotent',
    'producer-transactional': 'Produce — transactional (exactly-once)',
    'producer-roundtrip-steady': 'Produce + consume round-trip',
    'consumer': 'Consume — messages',
    'consumer-batch': 'Consume — batches',
    'consumer-raw': 'Consume — raw bytes',
    'consumer-raw-batch': 'Consume — raw byte batches',
    'consumer-follower-recovery': 'Consume — follower errors with strict record sequence checks',
}

# Ratios inside this band read as "on par": same-VM pairing removes most noise,
# but run-to-run variation still makes small deltas meaningless to users.
_PARITY_LOW = 0.95
_PARITY_HIGH = 1.05


def results_with_run_metadata(data):
    """Flatten a result envelope while retaining run-level pairing metadata."""
    raw_results = data.get('results') if isinstance(data, dict) else None
    if not isinstance(raw_results, list):
        return [data]

    metadata_fields = (
        'pairedClientOrder',
        'pairedSampleIndex',
        'pairedSampleCount',
        # Each lane runs on its own VM, so the host travels with every result.
        'hostCpuModel',
        'hostL3CacheSize',
        # Set when a lane's results come from a separate job (and VM), e.g. "variants".
        'laneJob',
    )
    results = []
    for raw_result in raw_results:
        result = dict(raw_result)
        for field in metadata_fields:
            if field in data and field not in result:
                result[field] = data[field]
        results.append(result)
    return results


def group_by_scenario(results):
    """Group results by (scenario, broker_count) tuple, split into producer and consumer."""
    scenario_groups = defaultdict(list)
    for r in results:
        broker_count = r.get('brokerCount', 1)
        key = (r.get('scenario', 'unknown'), broker_count)
        scenario_groups[key].append(r)

    producer = {k: v for k, v in scenario_groups.items() if 'producer' in k[0]}
    consumer = {k: v for k, v in scenario_groups.items() if 'consumer' in k[0]}
    return producer, consumer


def scenario_title(scenario_key, fallback_prefix=''):
    """Get the display title for a (scenario_name, broker_count) tuple key."""
    scenario, broker_count = scenario_key
    base_title = SCENARIO_TITLES.get(scenario, f"{fallback_prefix}({scenario})" if fallback_prefix else scenario)
    if broker_count > 1:
        return f"{base_title}, {broker_count} Brokers"
    return base_title


def format_bytes(num_bytes):
    """Format a byte count as a human-readable string."""
    if num_bytes is None:
        return 'N/A'
    if num_bytes < 1024:
        return f"{num_bytes} B"
    elif num_bytes < 1024 * 1024:
        return f"{num_bytes / 1024:.2f} KB"
    elif num_bytes < 1024 * 1024 * 1024:
        return f"{num_bytes / (1024 * 1024):.2f} MB"
    else:
        return f"{num_bytes / (1024 * 1024 * 1024):.2f} GB"


def cpu_micros_per_message(result):
    """CPU microseconds per message, derived when older result files omit it."""
    cpu_us_per_msg = result.get('cpuMicrosPerMessage')
    if cpu_us_per_msg is not None:
        return cpu_us_per_msg

    cpu_time_seconds = result.get('cpuTimeSeconds')
    total_messages = result.get('throughput', {}).get('totalMessages', 0)
    if cpu_time_seconds is None or not total_messages:
        return None
    return cpu_time_seconds * 1_000_000 / total_messages


def cpu_micros_per_request(result):
    """CPU microseconds per produce request, derived when needed."""
    cpu_us_per_request = result.get('cpuMicrosPerRequest')
    if cpu_us_per_request is not None:
        return cpu_us_per_request

    cpu_time_seconds = result.get('cpuTimeSeconds')
    request_count = result.get('produceRequestCount')
    if request_count is None:
        request_count = (result.get('producerDeliveryDiagnostics') or {}).get('produceRequestCount')
    if cpu_time_seconds is None or not request_count:
        return None
    return cpu_time_seconds * 1_000_000 / request_count


def average_cores_used(result):
    """Average cores used, derived when older result files omit it."""
    cores_used = result.get('standingCores', result.get('averageCoresUsed'))
    if cores_used is not None:
        return cores_used

    cpu_time_seconds = result.get('cpuTimeSeconds')
    elapsed_seconds = result.get('throughput', {}).get('elapsedSeconds', 0)
    if cpu_time_seconds is None or not elapsed_seconds:
        return None
    return cpu_time_seconds / elapsed_seconds


def format_cpu_columns(result):
    """Format CPU-per-message, CPU-per-request, and standing cores."""
    cpu_us_per_msg = cpu_micros_per_message(result)
    cpu_us_per_request = cpu_micros_per_request(result)
    cores_used = average_cores_used(result)
    return (
        f"{cpu_us_per_msg:.2f}" if cpu_us_per_msg is not None else '-',
        f"{cpu_us_per_request:.2f}" if cpu_us_per_request is not None else '-',
        f"{cores_used:.2f}" if cores_used is not None else '-',
    )


def median_cpu_micros(results):
    """Median CPU μs/message across a client's samples, or None when unavailable."""
    samples = [
        value for result in results
        if (value := cpu_micros_per_message(result)) is not None
    ]
    return median(samples) if samples else None


def effective_rate(result):
    """Headline throughput. The selection policy (broker-confirmed delivered rate when
    measured, else the client-side tracker average) lives in StressTestResult and is
    serialized as effectiveMessagesPerSecond; the throughput fallback here only covers
    result files written before that field existed."""
    rate = result.get('effectiveMessagesPerSecond')
    if rate is not None:
        return rate
    return result.get('throughput', {}).get('averageMessagesPerSecond', 0)


def effective_mb_rate(result):
    rate = result.get('effectiveMegabytesPerSecond')
    if rate is not None:
        return rate
    return result.get('throughput', {}).get('averageMegabytesPerSecond', 0)


def accepted_messages_per_second(result):
    """Client-side mean rate for producer results with delivered throughput."""
    accepted = result.get('acceptedMessagesPerSecond')
    if accepted is not None:
        return accepted
    if result.get('deliveredMessages') is not None:
        return result.get('throughput', {}).get('averageMessagesPerSecond')
    return None


def _samples_cover_partial_run(result):
    """Round-trip results sample only the produce phase, while the headline rate spans
    produce plus consume-side validation. Interval statistics over that partial window
    (median, drift, slope) are not comparable with the headline, so reports omit them.

    roundTripSteadySeconds also marks stored stress-history observations, which keep the
    old produce-only median beside the whole-run rate; ignoring it keeps trend bands on
    the whole-run rate that current results report (#5040)."""
    return (
        result.get('roundTripPhases') is not None
        or result.get('roundTripSteadySeconds') is not None
    )


def median_interval_rate(result):
    """Median sampled client-side interval throughput, or None for old result files."""
    if result.get('isMessageBounded') or _samples_cover_partial_run(result):
        return None

    rate = result.get('medianIntervalMessagesPerSecond')
    if rate is not None:
        return rate

    samples = result.get('throughput', {}).get('messagesPerSecondSamples') or []
    finite_samples = [
        sample for sample in samples
        if isinstance(sample, (int, float)) and isfinite(sample)
    ]
    if not finite_samples:
        return None
    return median(finite_samples)


def intra_run_throughput(result):
    """Return C#-computed intra-run metrics, or None for older result files."""
    if result.get('isMessageBounded') or _samples_cover_partial_run(result):
        return None

    numeric_fields = {
        'steadyStatePeakRatio': result.get('steadyStatePeakRatio'),
        'driftPercent': result.get('intraRunDriftPercent'),
        'slopePercentPerMinute': result.get('throughputSlopePercentPerMinute'),
        'steadyStatePeakRatioThreshold': result.get('steadyStatePeakRatioThreshold'),
        'slopePercentPerMinuteThreshold': result.get(
            'throughputSlopePercentPerMinuteThreshold'
        ),
    }
    if any(
        not isinstance(value, (int, float))
        or isinstance(value, bool)
        or not isfinite(value)
        for value in numeric_fields.values()
    ):
        return None

    boolean_fields = {
        'steadyStatePeakThresholdBreached': result.get(
            'steadyStatePeakThresholdBreached'
        ),
        'slopeThresholdBreached': result.get('throughputSlopeThresholdBreached'),
        'thresholdBreached': result.get('intraRunThroughputThresholdBreached'),
    }
    if any(not isinstance(value, bool) for value in boolean_fields.values()):
        return None

    return numeric_fields | boolean_fields


def paired_latency_thresholds(results):
    """Report each Dekaf lane against the delivery-latency product bars.

    Every row is a non-gating warning (``failureEligible`` is False): p95 against
    the configured delivery-latency target, and p50/p99 against the same-run
    Confluent control. The regression gate for latency lives in stress_trend.py,
    which trends each percentile against the lane's own history band; hard bars
    placed inside a lane's run-to-run noise made that gate flip on noise
    (producer-3b went red 8 of 10 weeks on a rotating metric with no change).
    """
    controls = {
        _latency_identity(result): result
        for result in results
        if str(result.get('client', '')).casefold() == 'confluent'
    }

    evaluations = []
    for result in results:
        client = str(result.get('client', ''))
        if not client.casefold().startswith('dekaf'):
            continue

        target_ms = result.get('deliveryLatencyTargetMs')
        p95_ms = delivery_latency_ms(result, 'p95Us')
        if _positive_finite_number(target_ms) and p95_ms is not None:
            evaluations.append(_product_bar(
                result,
                'latencyP95TargetRatio',
                'Delivery latency p95 / target',
                p95_ms / target_ms,
                LATENCY_TARGET_P95_MULTIPLIER,
            ))

        # Multi-connection Dekaf variants use their own throughput profile and have no
        # like-for-like Confluent pair, but the absolute configured target still applies.
        if client.casefold() != 'dekaf':
            continue

        control = controls.get(_latency_identity(result))
        if control is None:
            continue

        for field, metric, label in (
            ('p50Us', 'latencyP50Ratio', 'Delivery latency p50 / Confluent'),
            ('p99Us', 'latencyP99Ratio', 'Delivery latency p99 / Confluent'),
        ):
            current = delivery_latency_ms(result, field)
            reference = delivery_latency_ms(control, field)
            if current is None or reference is None:
                continue
            evaluations.append(_product_bar(
                result, metric, label, current / reference, LATENCY_RATIO_THRESHOLD
            ))
    return evaluations


def _product_bar(result, metric, label, ratio, limit):
    breached = ratio > limit
    return {
        'scenario': _latency_scenario_label(result),
        'metric': metric,
        'metricLabel': f'{label} (product bar)',
        'current': ratio,
        'baselineCount': 0,
        'median': None,
        'mad': None,
        'lower': None,
        'upper': limit,
        'status': 'regression' if breached else 'stable',
        'repeatedRegression': False,
        'thresholdBreach': breached,
        'thresholdDirection': 'maximum',
        'latencyThreshold': True,
        'failureEligible': False,
    }


def _positive_finite_number(value):
    return (
        isinstance(value, (int, float))
        and not isinstance(value, bool)
        and isfinite(value)
        and value > 0
    )


def _latency_identity(result):
    return (
        str(result.get('scenario', 'unknown')).casefold(),
        result.get('brokerCount', 1),
        result.get('durationMinutes'),
        result.get('messageSizeBytes'),
        _latency_consumer_seed_batch_size(result),
        _latency_roundtrip_messages(result),
        result.get('roundTripSteadySeconds'),
        paired_order_identity(result),
    )


# The client orders a balanced pair must cover. Shared by the docs
# "Order-Balanced Aggregate" table and the trend gate's aggregate series so the
# two cannot silently disagree about what counts as a balanced pair.
PAIRED_ORDER_LABELS = frozenset({'dekaf-first', 'confluent-first'})


def paired_order_identity(result):
    """Use client order as an identity dimension only for repeated paired samples."""
    sample_count = result.get('pairedSampleCount')
    if isinstance(sample_count, int) and sample_count > 1:
        return result.get('pairedClientOrder')
    return None


def _latency_consumer_seed_batch_size(result):
    value = result.get('consumerSeedBatchSizeBytes')
    if value is not None:
        return value
    scenario = str(result.get('scenario', '')).casefold()
    return 16_384 if scenario.startswith('consumer') else None


def _latency_roundtrip_messages(result):
    if result.get('roundTripSteadySeconds') is not None:
        return None
    validation = result.get('roundTripValidation')
    if isinstance(validation, dict):
        return validation.get('expectedMessages', result.get('roundTripMessages'))
    return result.get('roundTripMessages')


def _latency_scenario_label(result):
    brokers = result.get('brokerCount', 1)
    label = (
        f"{result.get('scenario', 'unknown')} / {result.get('client', 'unknown')} / "
        f"{brokers} broker{'s' if brokers != 1 else ''} / "
        f"{result.get('messageSizeBytes', '?')}B / {result.get('durationMinutes', '?')}m"
    )
    order = paired_order_identity(result)
    if order is not None:
        label += f" / {order}"
    return label


def comparison_rate(result):
    """Rate used for ranking and ratios: median interval rate when present, else headline rate."""
    rate = median_interval_rate(result)
    return rate if rate is not None else effective_rate(result)


def delivery_latency_ms(result, field):
    """Sampled delivery-latency percentile in milliseconds, or None when absent."""
    latency = result.get('latency')
    if not isinstance(latency, dict):
        return None
    value = latency.get(field)
    if not _positive_finite_number(value):
        return None
    return value / 1_000


def geometric_mean(values):
    """Geometric mean for positive finite benchmark samples."""
    samples = list(values)
    if not samples or any(
        not isinstance(value, (int, float))
        or isinstance(value, bool)
        or not isfinite(value)
        or value <= 0
        for value in samples
    ):
        return None
    return exp(sum(log(value) for value in samples) / len(samples))


def client_sample_groups(results):
    """Group exact client variants while preserving their published display names."""
    groups = {}
    for result in results:
        client = str(result.get('client', 'Unknown'))
        key = client.casefold()
        if key not in groups:
            groups[key] = {'client': client, 'results': []}
        groups[key]['results'].append(result)
    return groups


def aggregate_client_rate(results):
    """Aggregate repeated comparison samples without overweighting either run order."""
    return geometric_mean([comparison_rate(result) for result in results])


def format_order_balanced_aggregate(results):
    """Summarize repeated same-VM samples when both paired client orders are present."""
    groups = client_sample_groups(results)
    dekaf = groups.get('dekaf')
    confluent = groups.get('confluent')
    if not dekaf or not confluent:
        return []

    if any(
        not PAIRED_ORDER_LABELS.issubset({
            str(result.get('pairedClientOrder', '')).casefold()
            for result in group['results']
        })
        for group in (dekaf, confluent)
    ):
        return []

    dekaf_aggregate = aggregate_client_rate(dekaf['results'])
    confluent_aggregate = aggregate_client_rate(confluent['results'])
    if dekaf_aggregate is None or confluent_aggregate is None:
        return []

    lines = [
        "### Order-Balanced Aggregate",
        "",
        "| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |",
        "|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|",
    ]
    for group, aggregate_rate in (
        (dekaf, dekaf_aggregate),
        (confluent, confluent_aggregate),
    ):
        samples = group['results']
        rates = [comparison_rate(result) for result in samples]
        median_cpu = median_cpu_micros(samples)
        cpu = f"{median_cpu:.2f}" if median_cpu is not None else '-'
        ratio = aggregate_rate / confluent_aggregate
        lines.append(
            f"| {group['client']} | {len(samples)} | {aggregate_rate:,.0f} | "
            f"{min(rates):,.0f}–{max(rates):,.0f} | {cpu} | {ratio:.2f}x |"
        )

    lines.extend([
        "",
        "*The aggregate uses the geometric mean across balanced same-VM samples run in "
        "both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*",
        "",
    ])
    return lines


def allocated_per_message(result):
    """Heap allocation per application message, or None when unavailable."""
    serialized = result.get('allocatedBytesPerMessage')
    if serialized is not None:
        return serialized

    gc = result.get('gcStats', {})
    allocated = gc.get('allocatedBytes')
    total_messages = result.get('throughput', {}).get('totalMessages', 0)
    if allocated is None or not total_messages:
        return None
    return allocated / total_messages


def find_confluent_baseline(results, lane_job=None):
    """Find Confluent throughput as a baseline for ratio calculations.

    Only rows from the same job (``laneJob``, so the same VM) count: a separate
    job's Dekaf rows compare with that job's own Confluent control, never with
    the paired job's. Returns None when no such Confluent rows exist (Dekaf-only
    scenarios, single-client dispatches, older variant runs without a control)
    so the ratio column renders '-' instead of a cross-VM or self-referential
    ratio that reads as a Confluent comparison.
    """
    confluent_results = [
        result for result in results
        if str(result.get('client', '')).casefold().startswith('confluent')
        and result.get('laneJob') == lane_job
    ]
    if not confluent_results:
        return None
    return aggregate_client_rate(confluent_results)


def throughput_sort_key(result):
    """Median sampled throughput leads current reports; old results keep headline order."""
    cpu_us_per_msg = cpu_micros_per_message(result)
    return -comparison_rate(result), cpu_us_per_msg if cpu_us_per_msg is not None else float('inf')


def workload_label(results):
    """Human-readable workload shape (duration, message size, seed batches)."""
    message_size = results[0].get('messageSizeBytes', 'N/A')
    seed_batch_size = results[0].get('consumerSeedBatchSizeBytes')

    # Round-trip lanes bound their produce phase by RoundTripSteadySeconds (and a log
    # budget that can end it sooner), not by the suite-wide duration.
    roundtrip_seconds = results[0].get('roundTripSteadySeconds')
    if roundtrip_seconds is not None:
        window = f"up to {roundtrip_seconds}s producer window"
    else:
        window = f"{results[0].get('durationMinutes', 'N/A')} minutes"

    workload = f"{window}, {message_size}B messages"
    if seed_batch_size is not None:
        workload += f", {seed_batch_size:,}B seed batches"
    return workload


def host_cpu_label(result):
    """The host CPU a result ran on, or None when the result does not record it."""
    model = result.get('hostCpuModel')
    if not model:
        return None
    return f"{model} (L3 {result.get('hostL3CacheSize') or 'unknown'})"


def recorded_cpus_differ(results):
    """True when rows record different host CPUs: different models, or one model with
    different known L3 sizes. A missing model or L3 size is unknown, not different."""
    models = {r.get('hostCpuModel') for r in results if r.get('hostCpuModel')}
    if len(models) > 1:
        return True
    l3_sizes = {r.get('hostL3CacheSize') for r in results if r.get('hostCpuModel') and r.get('hostL3CacheSize')}
    return len(l3_sizes) > 1


def format_throughput_table(results, title, include_ratio=False):
    """Generate a markdown throughput table for a single scenario group.

    A falsy title omits the heading so callers can supply their own framing
    (mirrors format_gc_table)."""
    if not results:
        return []

    lines = []
    if title:
        lines.append(f"## {title} ({workload_label(results)})")
        lines.append("")

    lines.extend(format_order_balanced_aggregate(results))

    # Lanes split across jobs can land on different VM CPUs; name each row's host then,
    # because a cross-CPU throughput or CPU difference is hardware, not client behaviour.
    hosts = {host_cpu_label(r) for r in results}
    mixed_hosts = len(hosts) > 1
    # A row without CPU metadata (an older result or a failed probe) makes the hosts
    # unknown, not different; only distinct recorded CPUs prove a hardware difference.
    different_cpus = recorded_cpus_differ(results)
    missing_cpu_metadata = mixed_hosts and any(
        not r.get('hostCpuModel') or not r.get('hostL3CacheSize') for r in results)
    header = "| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |"
    divider = "|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|"
    if include_ratio:
        header += " Comparison Ratio |"
        divider += "------------------|"
    if mixed_hosts:
        header += " Host CPU |"
        divider += "----------|"
    lines.append(header)
    lines.append(divider)

    baselines = {r.get('laneJob'): find_confluent_baseline(results, r.get('laneJob')) for r in results} if include_ratio else {}
    sorted_results = sorted(results, key=throughput_sort_key)
    client_counts = {
        key: len(group['results'])
        for key, group in client_sample_groups(results).items()
    }

    for r in sorted_results:
        client = r.get('client', 'Unknown')
        if client_counts.get(str(client).casefold(), 0) > 1:
            order = r.get('pairedClientOrder')
            if order:
                client = f"{client} ({order})"
        throughput = r.get('throughput', {})
        msg_sec = effective_rate(r)
        mb_sec = effective_mb_rate(r)
        median_rate = median_interval_rate(r)
        median_msg_sec = f"{median_rate:,.0f}" if median_rate is not None else '-'
        intra_run = intra_run_throughput(r)
        drift = f"{intra_run['driftPercent']:+.1f}%" if intra_run is not None else '-'
        slope = f"{intra_run['slopePercentPerMinute']:+.2f}%" if intra_run is not None else '-'
        accepted_rate = accepted_messages_per_second(r)
        accepted = f"{accepted_rate:,.0f}" if accepted_rate is not None else '-'
        errors = throughput.get('totalErrors', 0)
        cpu_us_per_msg, cpu_us_per_request, cores_used = format_cpu_columns(r)

        row = f"| {client} | {cpu_us_per_msg} | {cpu_us_per_request} | {msg_sec:,.0f} | {median_msg_sec} | {drift} | {slope} | {mb_sec:.2f} | {accepted} | {errors} | {cores_used} |"
        if include_ratio:
            baseline = baselines[r.get('laneJob')]
            ratio = comparison_rate(r) / baseline if _positive_finite_number(baseline) else None
            ratio_text = f"{ratio:.2f}x" if ratio is not None else '-'
            row += f" {ratio_text} |"
        if mixed_hosts:
            row += f" {host_cpu_label(r) or 'unknown'} |"
        lines.append(row)

    lines.append("")

    if different_cpus:
        lines.append("*⚠️ These rows ran on different host CPUs. Throughput and CPU differences between rows "
                     "on different hosts reflect hardware as well as the client; Comparison Ratio compares each row "
                     "only with the Confluent control from its own job and VM.*")
        lines.append("")
    if missing_cpu_metadata:
        lines.append("*⚠️ Some rows do not fully record their host CPU (`unknown`), so these rows may not share hardware. "
                     "Comparison Ratio compares each row only with the Confluent control from its own job and VM.*")
        lines.append("")

    if any(median_interval_rate(r) is not None for r in results):
        lines.append("*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*")
        lines.append("")
        lines.append("*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*")
        lines.append("")

    intra_run_metrics = None
    for result in results:
        intra_run_metrics = intra_run_throughput(result)
        if intra_run_metrics is not None:
            break
    if intra_run_metrics is not None:
        peak_threshold = intra_run_metrics['steadyStatePeakRatioThreshold']
        slope_threshold = intra_run_metrics['slopePercentPerMinuteThreshold']
        lines.append(
            "*Drift compares last-third with first-third average throughput. "
            "Slope is the normalized least-squares trend; steady-state below "
            f"{peak_threshold:.0%} of peak or slope below {slope_threshold:g}%/min "
            "fails the regression gate.*"
        )
        lines.append("")

    if any(r.get('deliveredMessages') is not None for r in results):
        lines.append("*Messages/sec counts broker-confirmed deliveries (end-offset delta). "
                     "Accepted msg/s is the client-side append rate — a large gap means messages "
                     "were buffered or dropped without ever reaching the broker.*")
        lines.append("")

    return lines


def format_connection_scale_timeline(results, title):
    """Correlate producer connection changes with the nearest throughput interval."""
    rows = []
    for result in results:
        diagnostics = result.get('producerDeliveryDiagnostics') or {}
        for event in diagnostics.get('connectionScaleEvents') or []:
            rows.append((result, event))
    if not rows:
        return []

    rows.sort(key=lambda row: row[1].get('occurredAtUtc', ''))
    lines = [
        f"## Connection Scale Timeline - {title}",
        "",
        "| Client | Event UTC | Broker | Connections | Buffer | Pressure (buffer/send) | Nearest throughput sample |",
        "|--------|-----------|-------:|-------------|-------:|------------------------|---------------------------|",
    ]
    for result, event in rows:
        event_time = _parse_timestamp(event.get('occurredAtUtc'))
        samples = result.get('throughput', {}).get('intervalSamples') or []
        timestamped_samples = [
            (sample, _parse_timestamp(sample.get('capturedAtUtc')))
            for sample in samples
        ]
        timestamped_samples = [
            (sample, captured_at)
            for sample, captured_at in timestamped_samples
            if captured_at is not None
        ]
        nearest = min(
            timestamped_samples,
            key=lambda item: abs((item[1] - event_time).total_seconds()),
            default=(None, None),
        )[0] if event_time is not None else None
        sample_text = '-'
        if nearest is not None:
            sample_text = (
                f"{nearest.get('elapsedSeconds', 0):.1f}s / "
                f"{nearest.get('messagesPerSecond', 0):,.0f} msg/s"
            )
        lines.append(
            f"| {result.get('client', 'Unknown')} | "
            f"{event.get('occurredAtUtc', '-')} | {event.get('brokerId', '-')} | "
            f"{event.get('oldConnectionCount', '-')}→{event.get('newConnectionCount', '-')} | "
            f"{event.get('bufferUtilization', 0):.0%} | "
            f"{event.get('bufferPressureDelta', 0):,}/{event.get('sendLoopPressureDelta', 0):,} | "
            f"{sample_text} |"
        )
    lines.append("")
    return lines


def format_producer_request_diagnostics(results, title):
    """Show per-broker ProduceRequest rate and average size so fragmentation is visible."""
    rows = [
        (result, diagnostic)
        for result in results
        for diagnostic in (
            (result.get('producerDeliveryDiagnostics') or {}).get('brokerProduceRequests') or []
        )
    ]
    if not rows:
        return []

    rows.sort(key=lambda row: (row[0].get('client', ''), row[1].get('brokerId', 0)))
    lines = [
        f"## Producer Request Diagnostics - {title}",
        "",
        "| Client | Broker | Requests | Requests/s | Avg bytes/request |",
        "|--------|-------:|---------:|-----------:|------------------:|",
    ]
    for result, diagnostic in rows:
        lines.append(
            f"| {result.get('client', 'Unknown')} | {diagnostic.get('brokerId', '-')} | "
            f"{diagnostic.get('requestCount', 0):,} | "
            f"{diagnostic.get('requestsPerSecond', 0):.2f} | "
            f"{format_bytes(diagnostic.get('averageRequestBytes', 0))} |"
        )

    lines.extend([
        "",
        "*Average bytes/request is Kafka ProduceRequest body bytes; smaller requests at higher request rates indicate batching fragmentation.*",
        "",
    ])
    return lines


def _sample_evenly(rows, maximum_rows):
    if len(rows) <= maximum_rows:
        return rows

    return [
        rows[round(index * (len(rows) - 1) / (maximum_rows - 1))]
        for index in range(maximum_rows)
    ]


def format_consumer_fetch_timeline(results, title):
    """Correlate consumer fetch diagnostics with throughput and connection reaps."""
    rows = [
        (result, sample)
        for result in results
        for sample in (result.get('consumerFetchDiagnostics') or {}).get('samples') or []
    ]
    if not rows:
        return []

    rows.sort(key=lambda row: row[1].get('capturedAtUtc', ''))
    displayed_rows = _sample_evenly(rows, MAX_TIMELINE_ROWS)
    omitted_rows = len(rows) - len(displayed_rows)
    lines = [
        f"## Consumer Fetch Timeline - {title}",
        "",
        "| Client | Interval end UTC | Fetch req/s | Bytes/fetch | Avg fetch RTT | Queues (pending / buffer / total) | Prefetched | Connection reaps | Nearest throughput |",
        "|--------|------------------|------------:|------------:|--------------:|----------------------------------:|-----------:|-----------------:|-------------------:|",
    ]

    for result, sample in displayed_rows:
        diagnostics = result.get('consumerFetchDiagnostics') or {}
        captured_at = _parse_timestamp(sample.get('capturedAtUtc'))
        timestamped_throughput = [
            (throughput, timestamp)
            for throughput in (result.get('throughput') or {}).get('intervalSamples') or []
            if (timestamp := _parse_timestamp(throughput.get('capturedAtUtc'))) is not None
        ]
        nearest = min(
            timestamped_throughput,
            key=lambda item: abs((item[1] - captured_at).total_seconds()),
            default=(None, None),
        )[0] if captured_at is not None else None
        throughput_text = '-'
        if nearest is not None:
            throughput_text = (
                f"{nearest.get('elapsedSeconds', 0):.0f}s / "
                f"{nearest.get('messagesPerSecond', 0):,.0f} msg/s"
            )

        interval_start = (
            captured_at - timedelta(seconds=sample.get('intervalSeconds', 0))
            if captured_at is not None else None
        )
        reaps = sum(
            1
            for reap in diagnostics.get('connectionReapEvents') or []
            if interval_start is not None
            and (occurred_at := _parse_timestamp(reap.get('occurredAtUtc'))) is not None
            and interval_start < occurred_at <= captured_at
        )
        reap_text = '-' if reaps == 0 else f"{reaps} reap{'s' if reaps != 1 else ''}"
        interval_end_text = (
            captured_at.strftime('%H:%M:%S')
            if captured_at is not None else sample.get('capturedAtUtc', '-')
        )

        lines.append(
            f"| {result.get('client', 'Unknown')} | {interval_end_text} | "
            f"{sample.get('fetchRequestsPerSecond', 0):.2f} | {format_bytes(sample.get('bytesPerFetch'))} | "
            f"{sample.get('averageFetchRttMs', 0):.2f}ms | "
            f"{sample.get('pendingFetchDepth', 0)} / {sample.get('prefetchBufferDepth', 0)} / "
            f"{sample.get('prefetchDepth', 0)} | {format_bytes(sample.get('prefetchedBytes'))} | "
            f"{reap_text} | {throughput_text} |"
        )

    if omitted_rows > 0:
        lines.append(
            f"*{omitted_rows:,} fetch sample(s) omitted; rows sampled across the full timeline.*"
        )

    lines.extend([
        "",
        "*Bytes/fetch is consumed message payload bytes divided by completed fetch requests for the interval; queue depths are point-in-time samples.*",
        "",
    ])
    return lines


def format_producer_budget_timeline(results, title):
    """Correlate producer budget/rate/probe state with throughput intervals."""
    rows = []
    for result in results:
        diagnostics = result.get('producerDeliveryDiagnostics') or {}
        for sample in diagnostics.get('brokerBudgetSamples') or []:
            rows.append((result, sample))
    if not rows:
        return []

    rows.sort(key=lambda row: row[1].get('capturedAtUtc', ''))
    displayed_rows = _sample_evenly(rows, MAX_TIMELINE_ROWS)
    omitted_rows = len(rows) - len(displayed_rows)
    lines = [
        f"## Producer Budget Timeline - {title}",
        "",
        "| Client | Sample UTC | Broker | Budget / unacked | Max rate | Probe success/failure | Admission blocks | Nearest throughput sample |",
        "|--------|------------|-------:|------------------|---------:|----------------------:|-----------------:|---------------------------|",
    ]
    for result, sample in displayed_rows:
        sample_time = _parse_timestamp(sample.get('capturedAtUtc'))
        intervals = result.get('throughput', {}).get('intervalSamples') or []
        timestamped_intervals = [
            (interval, _parse_timestamp(interval.get('capturedAtUtc')))
            for interval in intervals
        ]
        timestamped_intervals = [
            (interval, captured_at)
            for interval, captured_at in timestamped_intervals
            if captured_at is not None
        ]
        nearest = min(
            timestamped_intervals,
            key=lambda item: abs((item[1] - sample_time).total_seconds()),
            default=(None, None),
        )[0] if sample_time is not None else None
        throughput = '-'
        if nearest is not None:
            throughput = (
                f"{nearest.get('elapsedSeconds', 0):.1f}s / "
                f"{nearest.get('messagesPerSecond', 0):,.0f} msg/s"
            )
        lines.append(
            f"| {result.get('client', 'Unknown')} | {sample.get('capturedAtUtc', '-')} | "
            f"{sample.get('brokerId', '-')} | "
            f"{sample.get('budgetBytes', 0) / 1_048_576:.1f} MiB / "
            f"{sample.get('unackedBytes', 0) / 1_048_576:.1f} MiB | "
            f"{sample.get('maxRateBytesPerSec', 0) / 1_000_000:.1f} MB/s | "
            f"{sample.get('capacityProbeSuccessCount', 0):,}/"
            f"{sample.get('capacityProbeFailureCount', 0):,} | "
            f"{sample.get('admissionBlockCount', 0):,} | {throughput} |"
        )
    if omitted_rows > 0:
        lines.append(
            f"*{omitted_rows:,} budget sample(s) omitted; rows sampled across the full timeline.*"
        )
    lines.append("")
    return lines


def format_budget_probe_timeline(results, title):
    """Show bounded per-broker min-RTT and capacity probe state transitions."""
    rows = [
        (result, event)
        for result in results
        for event in (result.get('producerDeliveryDiagnostics') or {}).get('budgetProbeEvents') or []
    ]
    if not rows:
        return []

    rows.sort(key=lambda row: row[1].get('occurredAtUtc', ''))
    displayed_rows = _sample_evenly(rows, MAX_TIMELINE_ROWS)
    lines = [
        f"## Producer Budget Probe Events - {title}",
        "",
        "| Client | UTC | Broker | Probe | Outcome | Duration | Budget / unacked |",
        "|--------|-----|-------:|-------|---------|---------:|------------------|",
    ]
    for result, event in displayed_rows:
        lines.append(
            f"| {result.get('client', 'Unknown')} | {event.get('occurredAtUtc', '-')} | "
            f"{event.get('brokerId', '-')} | {event.get('probeType', '-')} | "
            f"{event.get('outcome', '-')} | {event.get('durationMilliseconds', 0):,}ms | "
            f"{event.get('budgetBytes', 0) / 1_048_576:.1f} MiB / "
            f"{event.get('unackedBytes', 0) / 1_048_576:.1f} MiB |"
        )
    omitted_rows = len(rows) - len(displayed_rows)
    if omitted_rows > 0:
        lines.append(
            f"*{omitted_rows:,} probe event(s) omitted; rows sampled across the full timeline.*"
        )
    lines.append("")
    return lines


def format_admission_block_histogram(results, title):
    """Show completed contiguous admission-block episodes by log2 duration."""
    rows = []
    for result in results:
        diagnostics = result.get('producerDeliveryDiagnostics') or {}
        for budget in diagnostics.get('brokerBudgets') or []:
            histogram = budget.get('admissionBlockMicrosLog2Histogram') or []
            top_bucket = len(histogram) - 1
            for bucket, count in enumerate(histogram):
                if count:
                    rows.append((result, budget, bucket, top_bucket, count))
    if not rows:
        return []

    lines = [
        f"## Producer Admission Block Durations - {title}",
        "",
        "| Client | Broker | Duration bucket | Episodes |",
        "|--------|-------:|-----------------|---------:|",
    ]
    for result, budget, bucket, top_bucket, count in rows:
        lower_micros = 1 << bucket
        duration = (
            f"≥{lower_micros / 1000:.3f}ms"
            if bucket == top_bucket
            else f"{lower_micros / 1000:.3f}–{(1 << (bucket + 1)) / 1000:.3f}ms"
        )
        lines.append(
            f"| {result.get('client', 'Unknown')} | {budget.get('brokerId', '-')} | "
            f"{duration} | {count:,} |"
        )
    lines.append("")
    return lines


def format_latency_outlier_timeline(results, title):
    """Correlate sampled delivery stalls with scaling, throughput, and GC."""
    rows = [
        (result, sample)
        for result in results
        for sample in (result.get('latency') or {}).get('outlierSamples') or []
    ]
    if not rows:
        return []

    rows.sort(key=lambda row: row[1].get('startedAtUtc', ''))
    lines = [
        f"## Delivery Latency Outliers - {title}",
        "",
        "| Client | Message | Started UTC | Latency | Correlated signal | Probe windows in stall | Scale events in stall | Throughput interval | GC interval delta |",
        "|--------|--------:|-------------|--------:|------------------|------------------------|-----------------------|---------------------|-------------------|",
    ]
    for result, outlier in rows:
        started_at = _parse_timestamp(outlier.get('startedAtUtc'))
        completed_at = _parse_timestamp(outlier.get('completedAtUtc'))
        scale_events = []
        diagnostics = result.get('producerDeliveryDiagnostics') or {}
        for event in diagnostics.get('connectionScaleEvents') or []:
            occurred_at = _parse_timestamp(event.get('occurredAtUtc'))
            if started_at is not None and completed_at is not None and occurred_at is not None:
                if started_at <= occurred_at <= completed_at:
                    scale_events.append(event)
        probe_events = []
        for event in diagnostics.get('budgetProbeEvents') or []:
            occurred_at = _parse_timestamp(event.get('occurredAtUtc'))
            if started_at is None or completed_at is None or occurred_at is None:
                continue
            duration_ms = event.get('durationMilliseconds', 0)
            probe_started_at = occurred_at - timedelta(milliseconds=duration_ms)
            if probe_started_at <= completed_at and occurred_at >= started_at:
                probe_events.append(event)

        timestamped_samples = sorted(
            (
                (sample, captured_at)
                for sample in (result.get('throughput') or {}).get('intervalSamples') or []
                if (captured_at := _parse_timestamp(sample.get('capturedAtUtc'))) is not None
            ),
            key=lambda item: item[1],
        )
        completion_sample = None
        if completed_at is not None:
            completion_sample = next(
                (item for item in timestamped_samples if item[1] >= completed_at),
                min(
                    timestamped_samples,
                    key=lambda item: abs((item[1] - completed_at).total_seconds()),
                    default=None,
                ),
            )
        baseline_sample = None
        if started_at is not None:
            baseline_sample = next(
                (item for item in reversed(timestamped_samples) if item[1] <= started_at),
                None,
            )

        completion = completion_sample[0] if completion_sample else None
        baseline = baseline_sample[0] if baseline_sample else {}
        gen2_delta = max(0, (completion or {}).get('gen2Collections', 0) - baseline.get('gen2Collections', 0))
        pause_delta_ms = max(0, (completion or {}).get('gcPauseDurationMs', 0) - baseline.get('gcPauseDurationMs', 0))
        client_rate = result.get('medianIntervalMessagesPerSecond')
        if not isinstance(client_rate, (int, float)):
            client_rate = (result.get('throughput') or {}).get('averageMessagesPerSecond', 0)

        if scale_events:
            signal = 'connection transition'
        elif gen2_delta > 0 or pause_delta_ms >= 10:
            signal = 'GC pause'
        elif completion is not None and completion.get('messagesPerSecond', 0) < client_rate * 0.5:
            signal = 'throughput collapse'
        else:
            signal = 'broker/backlog (no scale or GC event)'

        scale_summary = '-'
        if scale_events:
            scale_summary = ', '.join(
                f"{event.get('brokerId', '-')}:{event.get('oldConnectionCount', '-')}→{event.get('newConnectionCount', '-')}"
                for event in scale_events
            )
        probe_summary = '-'
        if probe_events:
            probe_summary = ', '.join(
                f"{event.get('brokerId', '-')}:{event.get('probeType', '-')}/{event.get('outcome', '-')}"
                for event in probe_events
            )
        throughput_summary = '-'
        gc_summary = '-'
        if completion is not None:
            throughput_summary = (
                f"{completion.get('elapsedSeconds', 0):.1f}s / "
                f"{completion.get('messagesPerSecond', 0):,.0f} msg/s"
            )
            gc_summary = f"Gen2 +{gen2_delta:,} / pause +{pause_delta_ms:.1f}ms"
        latency_us = outlier.get('latencyUs', 0)
        latency_text = f"{latency_us / 1_000_000:.1f}s" if latency_us >= 1_000_000 else f"{latency_us / 1000:.1f}ms"
        message_index = outlier.get('messageIndex')
        message_text = '-' if message_index is None else f"{message_index:,}"
        lines.append(
            f"| {result.get('client', 'Unknown')} | {message_text} | "
            f"{outlier.get('startedAtUtc', '-')} | {latency_text} | {signal} | "
            f"{probe_summary} | {scale_summary} | {throughput_summary} | {gc_summary} |"
        )

    lines.extend([
        "",
        "*Probe overlap is temporal correlation only. Compare no-probe outliers, admission-block durations, GC, and throughput before attributing a stall.*",
        "",
    ])
    dropped = sum((result.get('latency') or {}).get('droppedOutlierSamples', 0) for result in results)
    if dropped > 0:
        lines.append(f"*{dropped:,} additional latency outlier sample(s) exceeded the bounded diagnostic capacity.*")
        lines.append("")
    return lines


def _parse_timestamp(value):
    if not isinstance(value, str):
        return None
    try:
        return datetime.fromisoformat(value.replace('Z', '+00:00'))
    except ValueError:
        return None


def format_gc_table(results, title="GC Statistics"):
    """Generate a markdown GC statistics table."""
    if not results:
        return []

    lines = []
    if title:
        lines.append(f"## {title}")
        lines.append("")
    lines.append("| Client | Scenario | Gen0 | Gen1 | Gen2 | Total Allocated | Alloc/msg |")
    lines.append("|--------|----------|------|------|------|-----------------|-----------|")

    for r in sorted(results, key=lambda x: (x.get('client', ''), x.get('scenario', ''), x.get('brokerCount', 1))):
        client = r.get('client', 'Unknown')
        scenario_key = (r.get('scenario', 'Unknown'), r.get('brokerCount', 1))
        label = scenario_title(scenario_key)
        gc = r.get('gcStats', {})
        allocated = gc.get('allocatedBytes')
        alloc_str = format_bytes(allocated)
        alloc_msg = allocated_per_message(r)
        alloc_msg_str = format_bytes(round(alloc_msg)) if alloc_msg is not None else 'N/A'
        lines.append(f"| {client} | {label} | {gc.get('gen0Collections', 0)} | {gc.get('gen1Collections', 0)} | {gc.get('gen2Collections', 0)} | {alloc_str} | {alloc_msg_str} |")

    lines.append("")
    if any(r.get('client', '').lower() == 'confluent' for r in results):
        lines.append("*Confluent.Kafka uses native librdkafka; .NET GC allocation counters exclude unmanaged allocations.*")
        lines.append("")
    return lines


def format_transaction_verification(results):
    """Generate committed/aborted read_committed verification rows when present."""
    transactional = [result for result in results if result.get('transactionVerification') is not None]
    if not transactional:
        return []

    lines = [
        "### Transaction Verification",
        "",
        "| Client | Accepted | Committed | Aborted | Delivered | Duplicates | Shortfall | Aborted leaks | Unexpected | Missing sentinels | Status |",
        "|--------|----------|-----------|---------|-----------|------------|-----------|---------------|------------|-------------------|--------|",
    ]
    failure_samples = []

    for result in sorted(transactional, key=lambda item: item.get('client', '')):
        verification = result['transactionVerification']
        successful = verification.get('isSuccessful')
        if successful is None:
            successful = all(verification.get(field, 0) == 0 for field in (
                'duplicateMessages',
                'shortfallMessages',
                'leakedAbortedMessages',
                'unexpectedMessages',
                'missingSentinelPartitions',
            ))

        values = [
            result.get('client', 'Unknown'),
            f"{verification.get('acceptedMessages', 0):,}",
            f"{verification.get('committedMessages', 0):,}",
            f"{verification.get('abortedMessages', 0):,}",
            f"{verification.get('deliveredMessages', 0):,}",
            f"{verification.get('duplicateMessages', 0):,}",
            f"{verification.get('shortfallMessages', 0):,}",
            f"{verification.get('leakedAbortedMessages', 0):,}",
            f"{verification.get('unexpectedMessages', 0):,}",
            f"{verification.get('missingSentinelPartitions', 0):,}",
            'PASS' if successful else 'FAIL',
        ]
        lines.append(f"| {' | '.join(values)} |")
        failure_samples.extend(
            (result.get('client', 'Unknown'), sample)
            for sample in verification.get('failureSamples', [])
        )

    lines.append("")
    if failure_samples:
        lines.append("**Transaction verification failure samples:**")
        lines.extend(f"- {client}: {sample}" for client, sample in failure_samples)
        lines.append("")
    return lines


def format_roundtrip_validation_table(results):
    """Generate strict content/order validation results when present."""
    validation_results = [r for r in results if r.get('roundTripValidation') is not None]
    if not validation_results:
        return []

    lines = [
        "### Round-Trip Validation",
        "",
        "| Client | Expected | Consumed | Missing | Duplicates | Corrupt | Out of Order | Wrong Partition | Unexpected | Timed Out | Result |",
        "|--------|----------|----------|---------|------------|---------|--------------|-----------------|------------|-----------|--------|",
    ]

    for result in sorted(validation_results, key=lambda item: item.get('client', '')):
        validation = result['roundTripValidation']
        success = validation.get('isSuccess', False)
        lines.append(
            f"| {result.get('client', 'Unknown')} | "
            f"{validation.get('expectedMessages', 0):,} | "
            f"{validation.get('consumedMessages', 0):,} | "
            f"{validation.get('missingMessages', 0):,} | "
            f"{validation.get('duplicateMessages', 0):,} | "
            f"{validation.get('corruptMessages', 0):,} | "
            f"{validation.get('outOfOrderMessages', 0):,} | "
            f"{validation.get('mispartitionedMessages', 0):,} | "
            f"{validation.get('unexpectedMessages', 0):,} | "
            f"{'yes' if validation.get('timedOut', False) else 'no'} | "
            f"{'PASS' if success else 'FAIL'} |"
        )

    lines.append("")
    return lines


def _times(value):
    return f"{value:.0f}×" if value >= 9.95 else f"{value:.1f}×"


def _describe_ratio(ratio, above, below):
    if ratio > _PARITY_HIGH:
        return f"{_times(ratio)} {above}"
    if ratio < _PARITY_LOW:
        return f"{_times(1 / ratio)} {below}"
    return "on par"


def describe_throughput_ratio(ratio):
    """Dekaf/Confluent throughput ratio as plain-language verdict text."""
    return _describe_ratio(ratio, 'faster', 'slower')


def describe_cpu_ratio(ratio):
    """Confluent/Dekaf CPU-per-message ratio as plain-language verdict text."""
    return _describe_ratio(ratio, 'less', 'more')


def docs_scenario_label(scenario_key):
    """Plain-language display label for a (scenario_name, broker_count) key."""
    scenario, broker_count = scenario_key
    label = DOCS_SCENARIO_LABELS.get(scenario, scenario)
    if broker_count > 1:
        label += f" ({broker_count} brokers)"
    return label


def _demote_heading(line):
    """Turn a markdown heading into bold text. Headings inside <details> would
    emit table-of-contents anchors that scroll into collapsed content."""
    if not line.startswith('#'):
        return line
    text = line.lstrip('#')
    if text.startswith(' '):
        return f"**{text[1:]}**"
    return line


def _details_section(summary, body_lines):
    return [
        "<details>",
        f"<summary>{summary}</summary>",
        "",
        *[_demote_heading(line) for line in body_lines],
        "</details>",
        "",
    ]


def _at_a_glance_row(scenario_key, scenario_results):
    # Multi-connection control-group variants (e.g. "Dekaf (3conn)") group under
    # their own client name and are deliberately excluded from the headline
    # comparison; they remain in the full per-scenario tables.
    groups = client_sample_groups(scenario_results)
    dekaf = groups.get('dekaf')
    if not dekaf:
        return None
    dekaf_rate = aggregate_client_rate(dekaf['results'])
    if dekaf_rate is None:
        return None

    label = docs_scenario_label(scenario_key)
    dekaf_cell = f"{dekaf_rate:,.0f} msg/s"

    confluent = groups.get('confluent')
    confluent_rate = aggregate_client_rate(confluent['results']) if confluent else None
    if confluent_rate is None:
        return f"| {label} | {dekaf_cell} | — | — | — |"

    throughput = describe_throughput_ratio(dekaf_rate / confluent_rate)

    cpu = '—'
    dekaf_cpu = median_cpu_micros(dekaf['results'])
    confluent_cpu = median_cpu_micros(confluent['results'])
    if dekaf_cpu and confluent_cpu:
        cpu = describe_cpu_ratio(confluent_cpu / dekaf_cpu)

    return (
        f"| {label} | {dekaf_cell} | {confluent_rate:,.0f} msg/s | "
        f"{throughput} | {cpu} |"
    )


def _compact_rate(value):
    if value >= 1_000_000:
        return f"{value / 1_000_000:.2f}M msg/s"
    if value >= 1_000:
        return f"{value / 1_000:.2f}K msg/s"
    return f"{value:,.0f} msg/s"


def format_comparison_charts(results):
    """Render paired throughput and CPU charts from the at-a-glance data."""
    producer_scenarios, consumer_scenarios = group_by_scenario(results)
    throughput_items = []
    cpu_items = []

    for scenarios in (producer_scenarios, consumer_scenarios):
        for scenario_key in sorted(scenarios):
            groups = client_sample_groups(scenarios[scenario_key])
            dekaf = groups.get('dekaf')
            confluent = groups.get('confluent')
            if not dekaf or not confluent:
                continue

            dekaf_rate = aggregate_client_rate(dekaf['results'])
            confluent_rate = aggregate_client_rate(confluent['results'])
            if dekaf_rate is None or confluent_rate is None:
                continue

            label = docs_scenario_label(scenario_key)
            throughput_ratio = dekaf_rate / confluent_rate
            throughput_items.append({
                'label': label,
                'dekaf': round(dekaf_rate, 4),
                'confluent': round(confluent_rate, 4),
                'dekafDisplay': f"{_compact_rate(dekaf_rate)} ({_times(throughput_ratio)})",
                'confluentDisplay': _compact_rate(confluent_rate),
            })

            dekaf_cpu = median_cpu_micros(dekaf['results'])
            confluent_cpu = median_cpu_micros(confluent['results'])
            if dekaf_cpu and confluent_cpu:
                cpu_ratio = confluent_cpu / dekaf_cpu
                cpu_items.append({
                    'label': label,
                    'dekaf': round(dekaf_cpu, 4),
                    'confluent': round(confluent_cpu, 4),
                    'dekafDisplay': f"{dekaf_cpu:.2f} μs/msg ({_times(cpu_ratio)} less)",
                    'confluentDisplay': f"{confluent_cpu:.2f} μs/msg",
                })

    if not throughput_items:
        return []

    lines = [
        "<ComparisonChartGrid>",
        "",
        "<ComparisonChart",
        '  title="Sustained throughput"',
        '  metric="Paired same-VM stress run"',
        '  description="Broker-confirmed messages per second for the same workload."',
        f"  items={{{json.dumps(throughput_items, ensure_ascii=False)}}}",
        "/>",
    ]

    if cpu_items:
        lines.extend([
            "",
            "<ComparisonChart",
            '  title="CPU cost per message"',
            '  metric="Median client CPU time"',
            '  description="CPU time needed to deliver one message; shorter bars are better."',
            '  better="lower"',
            f"  items={{{json.dumps(cpu_items, ensure_ascii=False)}}}",
            "/>",
        ])

    lines.extend(["", "</ComparisonChartGrid>", ""])
    return lines


def format_at_a_glance(results):
    """Headline scenario-by-scenario Dekaf vs Confluent comparison table."""
    producer_scenarios, consumer_scenarios = group_by_scenario(results)
    rows = []
    for scenarios in (producer_scenarios, consumer_scenarios):
        for scenario_key in sorted(scenarios):
            row = _at_a_glance_row(scenario_key, scenarios[scenario_key])
            if row is not None:
                rows.append(row)
    if not rows:
        return []

    return [
        "## At a glance",
        "",
        "Each row is a like-for-like comparison: both clients run the same sustained "
        "workload sequentially on the same VM, and repeated samples are aggregated "
        "with a geometric mean across both run orders.",
        "",
        *format_comparison_charts(results),
        "| Scenario | Dekaf | Confluent | Throughput | CPU per message |",
        "|---|--:|--:|---|---|",
        *rows,
        "",
        '*"On par" means within ±5% — differences that small are run-to-run noise. '
        '"CPU per message" compares the client CPU cost of delivering one message; '
        '"less" means Dekaf needs less CPU. Rows showing "—" have no Confluent '
        'counterpart in this run (for example, batch and raw consume APIs that '
        'librdkafka does not expose). The full per-run data is below.*',
        "",
    ]


def generate_docs_tables(results):
    """User-facing docs layout: at-a-glance verdicts with full tables collapsed.

    Engineering diagnostics (budget timelines, probe events, admission stalls,
    latency outliers) are deliberately omitted here — they live in the workflow
    run summary, which generate_scenario_tables continues to produce.
    """
    output = format_at_a_glance(results)

    producer_scenarios, consumer_scenarios = group_by_scenario(results)
    sections = []
    for scenarios, fallback_prefix in [(producer_scenarios, 'Producer '), (consumer_scenarios, 'Consumer ')]:
        for scenario_key in sorted(scenarios):
            title = scenario_title(scenario_key, fallback_prefix)
            scenario_results = scenarios[scenario_key]
            body = format_throughput_table(scenario_results, title=None)
            if body:
                sections.extend(_details_section(
                    f"{title} ({workload_label(scenario_results)})", body
                ))
            # Correctness verdicts stay visible: users should not have to expand
            # anything to see that validation passed.
            sections.extend(format_transaction_verification(scenario_results))
            sections.extend(format_roundtrip_validation_table(scenario_results))

    if sections:
        output.append("## Full results")
        output.append("")
        output.append(
            "Each section holds the measured per-run data behind the summary: "
            "repeated same-VM samples in both client orders, CPU per message and "
            "per request, and throughput drift across the run."
        )
        output.append("")
        output.extend(sections)

    gc_body = format_gc_table(results, title=None)
    if gc_body:
        output.extend(_details_section("Memory & GC statistics — latest run", gc_body))

    return output


def generate_scenario_tables(results, include_ratio=False):
    """Generate per-scenario throughput tables for all results."""
    producer_scenarios, consumer_scenarios = group_by_scenario(results)
    output = []

    for scenarios, fallback_prefix in [(producer_scenarios, 'Producer '), (consumer_scenarios, 'Consumer ')]:
        for scenario_key in sorted(scenarios):
            title = scenario_title(scenario_key, fallback_prefix)
            scenario_results = scenarios[scenario_key]
            output.extend(format_throughput_table(scenario_results, f"{title} Throughput", include_ratio=include_ratio))
            output.extend(format_connection_scale_timeline(scenario_results, title))
            output.extend(format_producer_request_diagnostics(scenario_results, title))
            output.extend(format_consumer_fetch_timeline(scenario_results, title))
            output.extend(format_producer_budget_timeline(scenario_results, title))
            output.extend(format_budget_probe_timeline(scenario_results, title))
            output.extend(format_admission_block_histogram(scenario_results, title))
            output.extend(format_latency_outlier_timeline(scenario_results, title))
            output.extend(format_transaction_verification(scenario_results))
            output.extend(format_roundtrip_validation_table(scenario_results))

    return output


_METHODOLOGY_BULLETS = [
    "- **Real Kafka**: Tests run against actual Apache Kafka instances",
    "- **CPU Isolation**: Brokers are pinned to dedicated cores and the client under test to one hardware thread on each of its own cores, with the SMT siblings outside both the client and broker CPU sets, so the client — not the broker — is the measured bottleneck and no two client or broker threads share a client core; Docker's daemons run on the broker cores",
    "- **Host Networking**: every broker runs on the host network, so no bridge or Docker port proxy sits between client and broker",
    "- **RAM-backed Broker Logs**: Kafka log dirs are mounted on tmpfs so disk I/O never caps broker ingestion",
    "- **Delivered Throughput**: producer tables report broker-confirmed throughput, measured as the end-offset delta across all partitions — not the client-side append rate, which can run far ahead of what the broker ever accepts",
    "- **Median Interval Throughput**: table order and comparison ratios use median sampled client-side msg/s when available, which is less sensitive to short late-run stalls than the whole-run mean",
    "- **Same-VM Pairing**: comparable Dekaf and Confluent scenarios run sequentially inside one job/VM; the fire-and-forget, idempotent and acks=all producer lanes and the 1-broker consumer lane run twice in opposite client orders and publish a geometric-mean aggregate, while other paired lanes alternate order by workflow run number",
    "- **Instrumentation Parity**: paired Dekaf/Confluent samples run Dekaf without its delivery diagnostics, whose per-batch tracing Confluent has no counterpart for; Dekaf-only runs (manual single-client dispatches, variants, A-B-A, profiling and the outbox lane) keep them",
    "- **Backpressure Parity**: both producers are bounded to the same 512 MB local buffer (Dekaf BufferMemory, librdkafka queue.buffering.max) and block on a full buffer, so neither client can absorb an unbounded backlog into RAM",
    "- **Consumer Loop Replay**: Consumer tests re-read a pre-seeded topic (seek to beginning when drained) instead of racing a live feeder, so the consumer itself is measured; table headings report the 16KB seed batch size because it amplifies per-batch costs relative to well-batched workloads",
    "- **Delivery Latency Sampling**: 1 in 1000 produced messages is awaited end-to-end to record true broker round-trip latency",
    "- **Adaptive-Connections Row**: the four paired fire-and-forget/idempotent producer lanes also run one Dekaf pass with the library default (adaptive connection scaling enabled, one connection to start), labelled `Dekaf (adaptive)`; like the 3-connection control it is excluded from the headline comparison, which stays pinned to one connection to match Confluent. Both Dekaf-only passes run in a separate job on their own VM together with a `Confluent (variants control)` pass, and their Comparison Ratio uses that same-VM control; when the two VMs have different CPUs the table also names each row's host CPU",
    "- **Round-Trip Correctness**: Bounded sequenced payloads are consumed back and checked for corruption, wrong partitions, gaps, duplicates, and reordering",
    "- **Round-Trip CPU Scope**: CPU time covers both bulk production and consumer validation; it is not a producer-only metric",
    "- **Round-Trip Alloc Scope**: the GC/alloc window likewise spans production plus consume-side validation; values are deliberately consumed as byte[] on both clients for parity, so each consumed payload is materialized as a fresh array (~152 B at 128 B messages) — the expected allocation floor for this lane, not a leak",
    "- **CPU Efficiency**: CPU time per message differentiates client efficiency even at equal throughput",
    "- **Noise-Aware Trends**: each scenario's throughput, CPU per message and Dekaf delivery-latency p50/p95/p99 are compared with its last 10 matching runs using a median ± 2×MAD band; one adverse excursion warns and two consecutive regressions fail the workflow, and paired lanes fail only when the same-run Dekaf/Confluent ratio regressed too",
    f"- **Latency Product Bars**: p95 within {LATENCY_TARGET_P95_MULTIPLIER:g}× the configured delivery-latency target and p50/p99 within {LATENCY_RATIO_THRESHOLD:g}× the same-run Confluent control are reported as product goals, not gates; a lane that misses a bar shows a warning until the trend band moves it",
    "- **Parallel Execution**: Each scenario runs in its own isolated environment",
    "- **Both Clients**: Direct comparison between Dekaf and Confluent.Kafka",
    "- **Memory Monitoring**: Tracks GC behavior and memory usage over time",
    "- **Error Rates**: Ensures stability under load",
]


def generate_docs_page(results, updated_at):
    """Render the complete docs/docs/stress-tests.md page."""
    output = [
        "---",
        "sidebar_position: 14",
        "---",
        "",
        "import ComparisonChart, {ComparisonChartGrid} from '@site/src/components/ComparisonChart';",
        "",
        "# Stress Test Results",
        "",
        "Long-running stress tests comparing sustained performance between Dekaf and Confluent.Kafka under real-world load.",
        "",
        f"**Last Updated:** {updated_at}",
        "",
        ":::info",
        "The paired Dekaf vs Confluent comparison runs on demand (`full_run=true` from main) and updates this page. ",
        "Manual dispatches stay Dekaf-only unless full_run explicitly requests the same paired publish path. ",
        "Tests measure sustained performance over 5+ minutes with real Kafka instances.",
        ":::",
        "",
    ]

    if results:
        output.extend(generate_docs_tables(results))
    else:
        output.extend([
            "## No Results Available",
            "",
            "Stress test results will appear here after the first successful run.",
            "",
        ])

    output.extend([
        "---",
        "",
        "## About These Tests",
        "",
        "Stress tests measure sustained performance over extended periods against real Kafka brokers, with both clients paired on the same VM for a fair comparison.",
        "",
        *_details_section(
            "Methodology — how these numbers are produced",
            [*_METHODOLOGY_BULLETS, ""],
        ),
    ])
    return "\n".join(output)


def main():
    parser = argparse.ArgumentParser(description=generate_docs_page.__doc__)
    parser.add_argument("--results-dir", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument(
        "--updated-at",
        default=datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M UTC"),
    )
    args = parser.parse_args()

    # Only result envelopes; watchdog diagnostics are separate JSON artifacts.
    json_files = sorted(glob.glob(
        f"{args.results_dir}/**/stress-test-results*.json", recursive=True
    ))
    results = []
    if json_files:
        latest_file = json_files[-1]
        print(f"Using: {latest_file}")
        with open(latest_file) as f:
            results = results_with_run_metadata(json.load(f))

    document = generate_docs_page(results, args.updated_at)
    output_path = Path(args.output)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(document, encoding="utf-8")
    print(f"Generated {output_path} with {len(document.splitlines())} lines")


if __name__ == "__main__":
    main()
