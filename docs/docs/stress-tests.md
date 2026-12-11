---
sidebar_position: 14
---

import ComparisonChart, {ComparisonChartGrid} from '@site/src/components/ComparisonChart';

# Stress Test Results

Long-running stress tests comparing sustained performance between Dekaf and Confluent.Kafka under real-world load.

**Last Updated:** 2026-12-11 13:13 UTC

:::info
The paired Dekaf vs Confluent comparison runs on demand (`full_run=true` from main) and updates this page. 
Manual dispatches stay Dekaf-only unless full_run explicitly requests the same paired publish path. 
Tests measure sustained performance over 15+ minutes with real Kafka instances.
:::

## At a glance

Each row is a like-for-like comparison: both clients run the same sustained workload sequentially on the same VM, and repeated samples are aggregated with a geometric mean across both run orders.

<ComparisonChartGrid>

<ComparisonChart
  title="Sustained throughput"
  metric="Paired same-VM stress run"
  description="Broker-confirmed messages per second for the same workload."
  items={[{"label": "Produce — fire-and-forget", "dekaf": 1447969.256, "confluent": 1167696.1446, "dekafDisplay": "1.45M msg/s (1.2×)", "confluentDisplay": "1.17M msg/s"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 1051029.0463, "confluent": 929280.3107, "dekafDisplay": "1.05M msg/s (1.1×)", "confluentDisplay": "929.28K msg/s"}, {"label": "Produce — acks=all", "dekaf": 1215094.1695, "confluent": 848833.7534, "dekafDisplay": "1.22M msg/s (1.4×)", "confluentDisplay": "848.83K msg/s"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 791213.7999, "confluent": 637490.6111, "dekafDisplay": "791.21K msg/s (1.2×)", "confluentDisplay": "637.49K msg/s"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 1318635.7286, "confluent": 1041813.6352, "dekafDisplay": "1.32M msg/s (1.3×)", "confluentDisplay": "1.04M msg/s"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 1097837.8938, "confluent": 832479.8227, "dekafDisplay": "1.10M msg/s (1.3×)", "confluentDisplay": "832.48K msg/s"}, {"label": "Produce + consume round-trip", "dekaf": 2434173.4584, "confluent": 1427264.5908, "dekafDisplay": "2.43M msg/s (1.7×)", "confluentDisplay": "1.43M msg/s"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 1214.7562, "confluent": 173.8759, "dekafDisplay": "1.21K msg/s (7.0×)", "confluentDisplay": "174 msg/s"}, {"label": "Consume — messages", "dekaf": 1718887.89, "confluent": 1226635.507, "dekafDisplay": "1.72M msg/s (1.4×)", "confluentDisplay": "1.23M msg/s"}]}
/>

<ComparisonChart
  title="CPU cost per message"
  metric="Median client CPU time"
  description="CPU time needed to deliver one message; shorter bars are better."
  better="lower"
  items={[{"label": "Produce — fire-and-forget", "dekaf": 0.6081, "confluent": 1.4765, "dekafDisplay": "0.61 μs/msg (2.4× less)", "confluentDisplay": "1.48 μs/msg"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 1.0466, "confluent": 1.7882, "dekafDisplay": "1.05 μs/msg (1.7× less)", "confluentDisplay": "1.79 μs/msg"}, {"label": "Produce — acks=all", "dekaf": 0.8272, "confluent": 2.0168, "dekafDisplay": "0.83 μs/msg (2.4× less)", "confluentDisplay": "2.02 μs/msg"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 1.3005, "confluent": 2.3813, "dekafDisplay": "1.30 μs/msg (1.8× less)", "confluentDisplay": "2.38 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 0.7842, "confluent": 1.7681, "dekafDisplay": "0.78 μs/msg (2.3× less)", "confluentDisplay": "1.77 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 0.9375, "confluent": 2.063, "dekafDisplay": "0.94 μs/msg (2.2× less)", "confluentDisplay": "2.06 μs/msg"}, {"label": "Produce + consume round-trip", "dekaf": 0.981, "confluent": 2.3567, "dekafDisplay": "0.98 μs/msg (2.4× less)", "confluentDisplay": "2.36 μs/msg"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 185.9707, "confluent": 205.6612, "dekafDisplay": "185.97 μs/msg (1.1× less)", "confluentDisplay": "205.66 μs/msg"}, {"label": "Consume — messages", "dekaf": 0.7525, "confluent": 1.1456, "dekafDisplay": "0.75 μs/msg (1.5× less)", "confluentDisplay": "1.15 μs/msg"}]}
/>

</ComparisonChartGrid>

| Scenario | Dekaf | Confluent | Throughput | CPU per message |
|---|--:|--:|---|---|
| Produce — fire-and-forget | 1,447,969 msg/s | 1,167,696 msg/s | 1.2× faster | 2.4× less |
| Produce — fire-and-forget (3 brokers) | 1,051,029 msg/s | 929,280 msg/s | 1.1× faster | 1.7× less |
| Produce — acks=all | 1,215,094 msg/s | 848,834 msg/s | 1.4× faster | 2.4× less |
| Produce — acks=all (3 brokers) | 791,214 msg/s | 637,491 msg/s | 1.2× faster | 1.8× less |
| Produce — fire-and-forget, idempotent | 1,318,636 msg/s | 1,041,814 msg/s | 1.3× faster | 2.3× less |
| Produce — fire-and-forget, idempotent (3 brokers) | 1,097,838 msg/s | 832,480 msg/s | 1.3× faster | 2.2× less |
| Produce + consume round-trip | 2,434,173 msg/s | 1,427,265 msg/s | 1.7× faster | 2.4× less |
| Produce — transactional (exactly-once) (3 brokers) | 1,215 msg/s | 174 msg/s | 7.0× faster | 1.1× less |
| Consume — messages | 1,718,888 msg/s | 1,226,636 msg/s | 1.4× faster | 1.5× less |
| Consume — batches | 1,758,260 msg/s | — | — | — |
| Consume — raw bytes | 3,746,097 msg/s | — | — | — |
| Consume — raw byte batches | 3,027,928 msg/s | — | — | — |

*"On par" means within ±5% — differences that small are run-to-run noise. "CPU per message" compares the client CPU cost of delivering one message; "less" means Dekaf needs less CPU. Rows showing "—" have no Confluent counterpart in this run (for example, batch and raw consume APIs that librdkafka does not expose). The full per-run data is below.*

## Full results

Each section holds the measured per-run data behind the summary: repeated same-VM samples in both client orders, CPU per message and per request, and throughput drift across the run.

<details>
<summary>Producer (Fire-and-Forget) (15 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,447,969 | 1,443,438–1,452,514 | 0.61 | 1.24x |
| Confluent | 2 | 1,167,696 | 1,158,687–1,176,775 | 1.48 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (3conn) | 0.61 | 602.03 | 2,246,762 | 2,267,639 | +6.0% | +0.86% | 2142.68 | 2,246,762 | 0 | 1.37 |
| Dekaf (adaptive) | 0.66 | 623.83 | 1,787,507 | 1,736,275 | -13.9% | -1.12% | 1704.70 | 1,787,507 | 0 | 1.17 |
| Dekaf (confluent-first) | 0.60 | 590.10 | 1,443,627 | 1,452,514 | -1.4% | -0.10% | 1376.75 | 1,443,627 | 0 | 0.86 |
| Dekaf (dekaf-first) | 0.62 | 604.69 | 1,436,836 | 1,443,438 | -0.7% | -0.03% | 1370.27 | 1,436,836 | 0 | 0.89 |
| Confluent (confluent-first) | 1.46 | - | 1,168,620 | 1,176,775 | -6.7% | -0.65% | 1114.48 | 1,168,620 | 0 | 1.71 |
| Confluent (dekaf-first) | 1.49 | - | 1,160,314 | 1,158,687 | -7.2% | -0.65% | 1106.56 | 1,160,314 | 0 | 1.73 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget), 3 Brokers (15 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (adaptive) | 0.91 | 837.46 | 1,258,481 | 1,258,994 | -6.9% | -0.54% | 1200.18 | 1,258,481 | 0 | 1.14 |
| Dekaf (3conn) | 0.91 | 816.18 | 1,232,352 | 1,252,713 | +28.3% | +2.24% | 1175.26 | 1,232,352 | 0 | 1.12 |
| Dekaf | 1.05 | 906.18 | 1,036,849 | 1,051,029 | +4.6% | +0.30% | 988.82 | 1,036,849 | 0 | 1.09 |
| Confluent | 1.79 | - | 927,364 | 929,280 | -2.0% | -0.19% | 884.40 | 927,364 | 0 | 1.66 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Acks All) (15 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,215,094 | 1,178,703–1,252,609 | 0.83 | 1.43x |
| Confluent | 2 | 848,834 | 844,120–853,573 | 2.02 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (dekaf-first) | 0.79 | 735.39 | 1,246,832 | 1,252,609 | -13.1% | -1.29% | 1189.07 | 1,246,832 | 0 | 0.98 |
| Dekaf (confluent-first) | 0.87 | 823.32 | 1,169,276 | 1,178,703 | -12.6% | -1.12% | 1115.11 | 1,169,276 | 0 | 1.01 |
| Confluent (confluent-first) | 2.02 | - | 859,056 | 853,573 | +34.3% | +2.99% | 819.26 | 859,056 | 0 | 1.73 |
| Confluent (dekaf-first) | 2.01 | - | 862,581 | 844,120 | -11.5% | -0.97% | 822.62 | 862,581 | 0 | 1.74 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Acks All), 3 Brokers (15 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 1.30 | 1223.37 | 792,879 | 791,214 | -7.4% | -0.70% | 756.15 | 792,879 | 0 | 1.03 |
| Confluent | 2.38 | - | 670,495 | 637,491 | +9.2% | +1.07% | 639.43 | 670,495 | 0 | 1.60 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget, Idempotent) (15 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,318,636 | 1,277,202–1,361,413 | 0.78 | 1.27x |
| Confluent | 2 | 1,041,814 | 1,024,488–1,059,433 | 1.77 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (3conn) | 0.71 | 714.54 | 2,211,997 | 2,221,719 | +3.8% | +0.08% | 2109.53 | 2,211,997 | 0 | 1.57 |
| Dekaf (adaptive) | 0.69 | 672.31 | 1,877,238 | 1,887,906 | +0.2% | +0.09% | 1790.27 | 1,877,238 | 0 | 1.30 |
| Dekaf (confluent-first) | 0.78 | 792.77 | 1,358,411 | 1,361,413 | +3.1% | +0.35% | 1295.48 | 1,358,411 | 0 | 1.06 |
| Dekaf (dekaf-first) | 0.79 | 774.67 | 1,257,503 | 1,277,202 | +0.9% | +0.14% | 1199.25 | 1,257,503 | 0 | 1.00 |
| Confluent (dekaf-first) | 1.75 | - | 993,701 | 1,059,433 | +9.6% | +0.76% | 947.67 | 993,701 | 0 | 1.74 |
| Confluent (confluent-first) | 1.79 | - | 963,692 | 1,024,488 | -3.8% | -0.34% | 919.05 | 963,692 | 0 | 1.72 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget, Idempotent), 3 Brokers (15 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (adaptive) | 0.90 | 896.74 | 1,231,724 | 1,271,020 | -12.3% | -1.05% | 1174.66 | 1,231,724 | 0 | 1.11 |
| Dekaf (3conn) | 0.90 | 888.43 | 1,232,422 | 1,242,767 | +2.1% | +0.08% | 1175.33 | 1,232,422 | 0 | 1.11 |
| Dekaf | 0.94 | 919.90 | 1,096,205 | 1,097,838 | +4.3% | +0.33% | 1045.42 | 1,096,205 | 0 | 1.03 |
| Confluent | 2.06 | - | 815,911 | 832,480 | -7.7% | -0.67% | 778.11 | 815,911 | 0 | 1.68 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer → Consumer Round-Trip Steady State (15 minutes, 128B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.98 | 3250.66 | 1,260,580 | 2,434,173 | +67.2% | +757.39% | 153.88 | 1,260,580 | 0 | 1.24 |
| Confluent | 2.36 | - | 121,767 | 1,427,265 | -0.9% | +4.91% | 14.86 | 121,767 | 0 | 0.29 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

### Round-Trip Validation

| Client | Expected | Consumed | Missing | Duplicates | Corrupt | Out of Order | Wrong Partition | Unexpected | Timed Out | Result |
|--------|----------|----------|---------|------------|---------|--------------|-----------------|------------|-----------|--------|
| Confluent | 19,792,477 | 19,792,477 | 0 | 0 | 0 | 0 | 0 | 0 | no | PASS |
| Dekaf | 19,792,477 | 19,792,477 | 0 | 0 | 0 | 0 | 0 | 0 | no | PASS |

<details>
<summary>Producer (Transactional EOS), 3 Brokers (15 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 185.97 | 185.97 | 918 | 1,215 | +12.0% | +1.00% | 0.88 | 1,224 | 0 | 0.23 |
| Confluent | 205.66 | - | 130 | 174 | -0.9% | -0.08% | 0.12 | 173 | 0 | 0.04 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

### Transaction Verification

| Client | Accepted | Committed | Aborted | Delivered | Duplicates | Shortfall | Aborted leaks | Unexpected | Missing sentinels | Status |
|--------|----------|-----------|---------|-----------|------------|-----------|---------------|------------|-------------------|--------|
| Confluent | 156,100 | 117,100 | 39,000 | 117,100 | 0 | 0 | 0 | 0 | 0 | PASS |
| Dekaf | 1,101,700 | 826,300 | 275,400 | 826,300 | 0 | 0 | 0 | 0 | 0 | PASS |

<details>
<summary>Consumer (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.75 | - | 1,717,249 | 1,718,888 | +8.1% | +0.79% | 1637.70 | - | 0 | 1.29 |
| Confluent | 1.15 | - | 1,144,996 | 1,226,636 | +2.0% | +0.18% | 1091.95 | - | 0 | 1.31 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Batch) (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.77 | - | 1,774,775 | 1,758,260 | -30.0% | -2.76% | 1692.56 | - | 0 | 1.37 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Bytes) (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.41 | - | 3,762,219 | 3,746,097 | -4.8% | -0.34% | 3587.93 | - | 0 | 1.53 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Batch) (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.53 | - | 3,015,186 | 3,027,928 | +7.6% | +0.66% | 2875.51 | - | 0 | 1.61 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Memory & GC statistics — latest run</summary>

| Client | Scenario | Gen0 | Gen1 | Gen2 | Total Allocated | Alloc/msg |
|--------|----------|------|------|------|-----------------|-----------|
| Confluent | Consumer | 61073 | 337 | 0 | 2341.84 GB | 2.38 KB |
| Confluent | Producer (Fire-and-Forget) | 215522 | 0 | 0 | 1253.46 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget) | 192732 | 0 | 0 | 1262.40 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget), 3 Brokers | 152235 | 0 | 0 | 1001.78 GB | 1.26 KB |
| Confluent | Producer (Acks All) | 151602 | 0 | 0 | 931.62 GB | 1.26 KB |
| Confluent | Producer (Acks All) | 137233 | 0 | 0 | 927.81 GB | 1.26 KB |
| Confluent | Producer (Acks All), 3 Brokers | 127241 | 0 | 0 | 724.25 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 181806 | 0 | 0 | 1073.22 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 162235 | 0 | 0 | 1041.03 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 154826 | 0 | 0 | 881.43 GB | 1.26 KB |
| Confluent | Producer → Consumer Round-Trip Steady State | 3695 | 2 | 0 | 17.56 GB | 953 B |
| Confluent | Producer (Transactional EOS), 3 Brokers | 112 | 1 | 1 | 347.75 MB | 2.28 KB |
| Dekaf | Consumer | 76514 | 8 | 0 | 2913.72 GB | 1.98 KB |
| Dekaf | Consumer (Batch) | 79089 | 0 | 0 | 3011.58 GB | 1.98 KB |
| Dekaf | Consumer (Raw Bytes) | 1 | 0 | 0 | 193.76 MB | 0 B |
| Dekaf | Consumer (Raw Batch) | 3 | 0 | 0 | 354.69 MB | 0 B |
| Dekaf | Producer (Fire-and-Forget) | 171 | 0 | 0 | 795.01 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget) | 193 | 0 | 0 | 772.52 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget), 3 Brokers | 179 | 1 | 1 | 737.02 MB | 1 B |
| Dekaf | Producer (Acks All) | 166 | 0 | 0 | 695.26 MB | 1 B |
| Dekaf | Producer (Acks All) | 160 | 1 | 1 | 659.57 MB | 1 B |
| Dekaf | Producer (Acks All), 3 Brokers | 94 | 3 | 3 | 477.29 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 149 | 1 | 1 | 607.63 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 148 | 1 | 1 | 613.96 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 149 | 1 | 1 | 645.24 MB | 1 B |
| Dekaf | Producer → Consumer Round-Trip Steady State | 594 | 3 | 1 | 2.82 GB | 153 B |
| Dekaf | Producer (Transactional EOS), 3 Brokers | 97 | 2 | 1 | 469.75 MB | 447 B |
| Dekaf (3conn) | Producer (Fire-and-Forget) | 385 | 1 | 0 | 1.45 GB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget), 3 Brokers | 255 | 4 | 1 | 944.16 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent) | 291 | 1 | 0 | 1.31 GB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 179 | 1 | 1 | 766.16 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget) | 298 | 0 | 0 | 1.18 GB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget), 3 Brokers | 219 | 0 | 0 | 941.12 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent) | 288 | 0 | 0 | 1.13 GB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 177 | 1 | 1 | 759.70 MB | 1 B |

*Confluent.Kafka uses native librdkafka; .NET GC allocation counters exclude unmanaged allocations.*

</details>

---

## About These Tests

Stress tests measure sustained performance over extended periods against real Kafka brokers, with both clients paired on the same VM for a fair comparison.

<details>
<summary>Methodology — how these numbers are produced</summary>

- **Real Kafka**: Tests run against actual Apache Kafka instances
- **CPU Isolation**: Brokers are pinned to dedicated cores and the client under test to its own cores, so the client — not the broker — is the measured bottleneck
- **RAM-backed Broker Logs**: Kafka log dirs are mounted on tmpfs so disk I/O never caps broker ingestion
- **Delivered Throughput**: producer tables report broker-confirmed throughput, measured as the end-offset delta across all partitions — not the client-side append rate, which can run far ahead of what the broker ever accepts
- **Median Interval Throughput**: table order and comparison ratios use median sampled client-side msg/s when available, which is less sensitive to short late-run stalls than the whole-run mean
- **Same-VM Pairing**: comparable Dekaf and Confluent scenarios run sequentially inside one job/VM; 1-broker producer acceptance lanes run twice in opposite client orders and publish a geometric-mean aggregate, while other lanes alternate order by workflow run number
- **Backpressure Parity**: both producers are bounded to the same 512 MB local buffer (Dekaf BufferMemory, librdkafka queue.buffering.max) and block on a full buffer, so neither client can absorb an unbounded backlog into RAM
- **Consumer Loop Replay**: Consumer tests re-read a pre-seeded topic (seek to beginning when drained) instead of racing a live feeder, so the consumer itself is measured; table headings report the 16KB seed batch size because it amplifies per-batch costs relative to well-batched workloads
- **Delivery Latency Sampling**: 1 in 1000 produced messages is awaited end-to-end to record true broker round-trip latency
- **Adaptive-Connections Row**: the four paired fire-and-forget/idempotent producer lanes also run one Dekaf pass with the library default (adaptive connection scaling enabled, one connection to start), labelled `Dekaf (adaptive)`; like the 3-connection control it is excluded from the headline comparison, which stays pinned to one connection to match Confluent
- **Round-Trip Correctness**: Bounded sequenced payloads are consumed back and checked for corruption, wrong partitions, gaps, duplicates, and reordering
- **Round-Trip CPU Scope**: CPU time covers both bulk production and consumer validation; it is not a producer-only metric
- **Round-Trip Alloc Scope**: the GC/alloc window likewise spans production plus consume-side validation; values are deliberately consumed as byte[] on both clients for parity, so each consumed payload is materialized as a fresh array (~152 B at 128 B messages) — the expected allocation floor for this lane, not a leak
- **CPU Efficiency**: CPU time per message differentiates client efficiency even at equal throughput
- **Noise-Aware Trends**: each scenario's throughput, CPU per message and Dekaf delivery-latency p50/p95/p99 are compared with its last 10 matching runs using a median ± 2×MAD band; one adverse excursion warns and two consecutive regressions fail the workflow, and paired lanes fail only when the same-run Dekaf/Confluent ratio regressed too
- **Latency Product Bars**: p95 within 3× the configured delivery-latency target and p50/p99 within 2× the same-run Confluent control are reported as product goals, not gates; a lane that misses a bar shows a warning until the trend band moves it
- **Parallel Execution**: Each scenario runs in its own isolated environment
- **Both Clients**: Direct comparison between Dekaf and Confluent.Kafka
- **Memory Monitoring**: Tracks GC behavior and memory usage over time
- **Error Rates**: Ensures stability under load

</details>
