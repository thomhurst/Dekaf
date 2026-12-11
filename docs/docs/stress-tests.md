---
sidebar_position: 14
---

import ComparisonChart, {ComparisonChartGrid} from '@site/src/components/ComparisonChart';

# Stress Test Results

Long-running stress tests comparing sustained performance between Dekaf and Confluent.Kafka under real-world load.

**Last Updated:** 2026-12-11 17:10 UTC

:::info
The paired Dekaf vs Confluent comparison runs on demand (`full_run=true` from main) and updates this page. 
Manual dispatches stay Dekaf-only unless full_run explicitly requests the same paired publish path. 
Tests measure sustained performance over 5+ minutes with real Kafka instances.
:::

## At a glance

Each row is a like-for-like comparison: both clients run the same sustained workload sequentially on the same VM, and repeated samples are aggregated with a geometric mean across both run orders.

<ComparisonChartGrid>

<ComparisonChart
  title="Sustained throughput"
  metric="Paired same-VM stress run"
  description="Broker-confirmed messages per second for the same workload."
  items={[{"label": "Produce — fire-and-forget", "dekaf": 1559320.9238, "confluent": 1371702.9605, "dekafDisplay": "1.56M msg/s (1.1×)", "confluentDisplay": "1.37M msg/s"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 1631222.7115, "confluent": 522412.7543, "dekafDisplay": "1.63M msg/s (3.1×)", "confluentDisplay": "522.41K msg/s"}, {"label": "Produce — acks=all", "dekaf": 1510464.9249, "confluent": 1029236.4874, "dekafDisplay": "1.51M msg/s (1.5×)", "confluentDisplay": "1.03M msg/s"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 1207023.3846, "confluent": 766526.0401, "dekafDisplay": "1.21M msg/s (1.6×)", "confluentDisplay": "766.53K msg/s"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 1599293.8343, "confluent": 876101.3582, "dekafDisplay": "1.60M msg/s (1.8×)", "confluentDisplay": "876.10K msg/s"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 1215613.6405, "confluent": 766594.3632, "dekafDisplay": "1.22M msg/s (1.6×)", "confluentDisplay": "766.59K msg/s"}, {"label": "Produce + consume round-trip", "dekaf": 1530757.9179, "confluent": 645252.7043, "dekafDisplay": "1.53M msg/s (2.4×)", "confluentDisplay": "645.25K msg/s"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 2296.9882, "confluent": 4197.2068, "dekafDisplay": "2.30K msg/s (0.5×)", "confluentDisplay": "4.20K msg/s"}, {"label": "Consume — messages", "dekaf": 1948116.8247, "confluent": 1109983.468, "dekafDisplay": "1.95M msg/s (1.8×)", "confluentDisplay": "1.11M msg/s"}]}
/>

<ComparisonChart
  title="CPU cost per message"
  metric="Median client CPU time"
  description="CPU time needed to deliver one message; shorter bars are better."
  better="lower"
  items={[{"label": "Produce — fire-and-forget", "dekaf": 0.735, "confluent": 1.4492, "dekafDisplay": "0.74 μs/msg (2.0× less)", "confluentDisplay": "1.45 μs/msg"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 1.2404, "confluent": 3.9433, "dekafDisplay": "1.24 μs/msg (3.2× less)", "confluentDisplay": "3.94 μs/msg"}, {"label": "Produce — acks=all", "dekaf": 0.8409, "confluent": 1.7966, "dekafDisplay": "0.84 μs/msg (2.1× less)", "confluentDisplay": "1.80 μs/msg"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 1.143, "confluent": 2.664, "dekafDisplay": "1.14 μs/msg (2.3× less)", "confluentDisplay": "2.66 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 0.8574, "confluent": 2.1719, "dekafDisplay": "0.86 μs/msg (2.5× less)", "confluentDisplay": "2.17 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 1.1247, "confluent": 2.666, "dekafDisplay": "1.12 μs/msg (2.4× less)", "confluentDisplay": "2.67 μs/msg"}, {"label": "Produce + consume round-trip", "dekaf": 0.7561, "confluent": 1.7608, "dekafDisplay": "0.76 μs/msg (2.3× less)", "confluentDisplay": "1.76 μs/msg"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 32.1555, "confluent": 15.9182, "dekafDisplay": "32.16 μs/msg (0.5× less)", "confluentDisplay": "15.92 μs/msg"}, {"label": "Consume — messages", "dekaf": 0.7107, "confluent": 1.4108, "dekafDisplay": "0.71 μs/msg (2.0× less)", "confluentDisplay": "1.41 μs/msg"}]}
/>

</ComparisonChartGrid>

| Scenario | Dekaf | Confluent | Throughput | CPU per message |
|---|--:|--:|---|---|
| Produce — fire-and-forget | 1,559,321 msg/s | 1,371,703 msg/s | 1.1× faster | 2.0× less |
| Produce — fire-and-forget (3 brokers) | 1,631,223 msg/s | 522,413 msg/s | 3.1× faster | 3.2× less |
| Produce — acks=all | 1,510,465 msg/s | 1,029,236 msg/s | 1.5× faster | 2.1× less |
| Produce — acks=all (3 brokers) | 1,207,023 msg/s | 766,526 msg/s | 1.6× faster | 2.3× less |
| Produce — fire-and-forget, idempotent | 1,599,294 msg/s | 876,101 msg/s | 1.8× faster | 2.5× less |
| Produce — fire-and-forget, idempotent (3 brokers) | 1,215,614 msg/s | 766,594 msg/s | 1.6× faster | 2.4× less |
| Produce + consume round-trip | 1,530,758 msg/s | 645,253 msg/s | 2.4× faster | 2.3× less |
| Produce — transactional (exactly-once) (3 brokers) | 2,297 msg/s | 4,197 msg/s | 1.8× slower | 2.0× more |
| Consume — messages | 1,948,117 msg/s | 1,109,983 msg/s | 1.8× faster | 2.0× less |
| Consume — batches | 2,325,712 msg/s | — | — | — |
| Consume — raw bytes | 3,662,462 msg/s | — | — | — |
| Consume — raw byte batches | 5,180,161 msg/s | — | — | — |

*"On par" means within ±5% — differences that small are run-to-run noise. "CPU per message" compares the client CPU cost of delivering one message; "less" means Dekaf needs less CPU. Rows showing "—" have no Confluent counterpart in this run (for example, batch and raw consume APIs that librdkafka does not expose). The full per-run data is below.*

## Full results

Each section holds the measured per-run data behind the summary: repeated same-VM samples in both client orders, CPU per message and per request, and throughput drift across the run.

<details>
<summary>Producer (Fire-and-Forget) (5 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,559,321 | 1,557,485–1,561,159 | 0.74 | 1.14x |
| Confluent | 2 | 1,371,703 | 1,342,275–1,401,776 | 1.45 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (3conn) | 0.71 | 697.70 | 2,282,591 | 2,287,785 | +11.5% | +3.28% | 2176.85 | 2,282,591 | 0 | 1.63 |
| Dekaf (adaptive) | 0.70 | 683.25 | 2,148,161 | 2,132,425 | -2.4% | -0.61% | 2048.65 | 2,148,161 | 0 | 1.51 |
| Dekaf (dekaf-first) | 0.71 | 694.67 | 1,558,416 | 1,561,159 | +0.6% | +0.17% | 1486.22 | 1,558,416 | 0 | 1.10 |
| Dekaf (confluent-first) | 0.76 | 740.72 | 1,548,197 | 1,557,485 | -1.1% | -0.21% | 1476.48 | 1,548,197 | 0 | 1.18 |
| Confluent (dekaf-first) | 1.37 | - | 1,394,004 | 1,401,776 | -0.7% | -0.07% | 1329.43 | 1,394,004 | 0 | 1.91 |
| Confluent (confluent-first) | 1.53 | - | 1,268,156 | 1,342,275 | -3.1% | -0.19% | 1209.41 | 1,268,156 | 0 | 1.94 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget), 3 Brokers (5 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,631,223 | 1,544,739–1,722,549 | 1.24 | 3.12x |
| Confluent | 2 | 522,413 | 521,534–523,293 | 3.94 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (dekaf-first) | 1.20 | 1182.22 | 1,655,228 | 1,722,549 | +11.8% | +3.04% | 1578.55 | 1,655,228 | 0 | 1.99 |
| Dekaf (confluent-first) | 1.28 | 1230.88 | 1,529,695 | 1,544,739 | -8.1% | -1.89% | 1458.83 | 1,529,695 | 0 | 1.96 |
| Dekaf (adaptive) | 1.49 | 1271.19 | 1,163,154 | 1,161,772 | +6.3% | +2.06% | 1109.27 | 1,163,154 | 0 | 1.73 |
| Dekaf (3conn) | 1.41 | 1146.60 | 1,079,138 | 1,085,097 | +1.6% | +0.40% | 1029.15 | 1,079,138 | 0 | 1.52 |
| Confluent (dekaf-first) | 3.93 | - | 540,987 | 523,293 | +1.1% | +0.53% | 515.93 | 540,987 | 0 | 2.13 |
| Confluent (confluent-first) | 3.95 | - | 529,440 | 521,534 | +3.0% | +0.75% | 504.91 | 529,440 | 0 | 2.09 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Acks All) (5 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,510,465 | 1,477,890–1,543,758 | 0.84 | 1.47x |
| Confluent | 2 | 1,029,236 | 869,371–1,218,499 | 1.80 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (dekaf-first) | 0.82 | 799.74 | 1,540,927 | 1,543,758 | +1.5% | +0.48% | 1469.54 | 1,540,927 | 0 | 1.26 |
| Dekaf (confluent-first) | 0.86 | 830.38 | 1,469,233 | 1,477,890 | +3.3% | +1.21% | 1401.17 | 1,469,233 | 0 | 1.27 |
| Confluent (dekaf-first) | 1.65 | - | 1,156,237 | 1,218,499 | +45.1% | +13.39% | 1102.67 | 1,156,237 | 0 | 1.91 |
| Confluent (confluent-first) | 1.94 | - | 986,677 | 869,371 | -6.2% | -0.06% | 940.97 | 986,677 | 0 | 1.92 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Acks All), 3 Brokers (5 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,207,023 | 1,171,098–1,244,051 | 1.14 | 1.57x |
| Confluent | 2 | 766,526 | 758,830–774,301 | 2.66 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (dekaf-first) | 1.10 | 1100.78 | 1,239,072 | 1,244,051 | +0.2% | +0.08% | 1181.67 | 1,239,072 | 0 | 1.36 |
| Dekaf (confluent-first) | 1.19 | 1144.06 | 1,164,528 | 1,171,098 | -0.4% | -0.19% | 1110.58 | 1,164,528 | 0 | 1.38 |
| Confluent (dekaf-first) | 2.66 | - | 777,403 | 774,301 | -0.4% | -0.24% | 741.39 | 777,403 | 0 | 2.07 |
| Confluent (confluent-first) | 2.67 | - | 778,582 | 758,830 | +2.6% | +0.36% | 742.51 | 778,582 | 0 | 2.08 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget, Idempotent) (5 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,599,294 | 1,594,087–1,604,518 | 0.86 | 1.83x |
| Confluent | 2 | 876,101 | 866,697–885,607 | 2.17 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (adaptive) | 0.72 | 698.01 | 2,262,191 | 2,247,378 | +5.0% | +1.38% | 2157.39 | 2,262,191 | 0 | 1.62 |
| Dekaf (3conn) | 0.71 | 693.07 | 2,238,129 | 2,220,169 | +3.5% | +0.76% | 2134.45 | 2,238,129 | 0 | 1.59 |
| Dekaf (confluent-first) | 0.85 | 823.29 | 1,596,066 | 1,604,518 | -3.6% | -1.07% | 1522.13 | 1,596,066 | 0 | 1.36 |
| Dekaf (dekaf-first) | 0.86 | 828.24 | 1,582,225 | 1,594,087 | -5.0% | -1.28% | 1508.93 | 1,582,225 | 0 | 1.36 |
| Confluent (dekaf-first) | 2.15 | - | 897,361 | 885,607 | +2.9% | +1.06% | 855.79 | 897,361 | 0 | 1.93 |
| Confluent (confluent-first) | 2.19 | - | 874,066 | 866,697 | +0.4% | -0.01% | 833.57 | 874,066 | 0 | 1.92 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget, Idempotent), 3 Brokers (5 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,215,614 | 1,170,230–1,262,757 | 1.12 | 1.59x |
| Confluent | 2 | 766,594 | 752,698–780,748 | 2.67 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (3conn) | 1.11 | 1128.25 | 1,486,157 | 1,511,507 | -7.0% | -1.89% | 1417.31 | 1,486,157 | 0 | 1.65 |
| Dekaf (adaptive) | 1.12 | 1135.63 | 1,486,575 | 1,502,122 | -0.3% | -0.41% | 1417.71 | 1,486,575 | 0 | 1.66 |
| Dekaf (dekaf-first) | 1.06 | 1021.60 | 1,241,761 | 1,262,757 | -5.2% | -1.32% | 1184.24 | 1,241,761 | 0 | 1.32 |
| Dekaf (confluent-first) | 1.19 | 1164.39 | 1,166,350 | 1,170,230 | +0.9% | +0.49% | 1112.32 | 1,166,350 | 0 | 1.39 |
| Confluent (dekaf-first) | 2.60 | - | 793,087 | 780,748 | -2.7% | -0.84% | 756.35 | 793,087 | 0 | 2.06 |
| Confluent (confluent-first) | 2.73 | - | 762,237 | 752,698 | -1.8% | -0.43% | 726.93 | 762,237 | 0 | 2.08 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer → Consumer Round-Trip Steady State (up to 60s producer window, 128B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.76 | 2389.45 | 1,530,758 | - | - | - | 186.86 | 1,530,758 | 0 | 1.16 |
| Confluent | 1.76 | - | 645,253 | - | - | - | 78.77 | 645,253 | 0 | 1.14 |

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

### Round-Trip Validation

| Client | Expected | Consumed | Missing | Duplicates | Corrupt | Out of Order | Wrong Partition | Unexpected | Timed Out | Result |
|--------|----------|----------|---------|------------|---------|--------------|-----------------|------------|-----------|--------|
| Confluent | 19,792,477 | 19,792,477 | 0 | 0 | 0 | 0 | 0 | 0 | no | PASS |
| Dekaf | 19,792,477 | 19,792,477 | 0 | 0 | 0 | 0 | 0 | 0 | no | PASS |

<details>
<summary>Producer (Transactional EOS), 3 Brokers (5 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Confluent | 15.92 | - | 3,112 | 4,197 | +5.0% | +1.15% | 2.97 | 4,150 | 0 | 0.07 |
| Dekaf | 32.16 | 639.77 | 1,705 | 2,297 | +3.1% | +0.79% | 1.63 | 2,273 | 0 | 0.07 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

### Transaction Verification

| Client | Accepted | Committed | Aborted | Delivered | Duplicates | Shortfall | Aborted leaks | Unexpected | Missing sentinels | Status |
|--------|----------|-----------|---------|-----------|------------|-----------|---------------|------------|-------------------|--------|
| Confluent | 1,244,900 | 933,700 | 311,200 | 933,700 | 0 | 0 | 0 | 0 | 0 | PASS |
| Dekaf | 681,900 | 511,500 | 170,400 | 511,500 | 0 | 0 | 0 | 0 | 0 | PASS |

<details>
<summary>Consumer (5 minutes, 1000B messages, 16,384B seed batches)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,948,117 | 1,937,488–1,958,804 | 0.71 | 1.76x |
| Confluent | 2 | 1,109,983 | 1,061,286–1,160,916 | 1.41 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (dekaf-first) | 0.71 | - | 1,933,153 | 1,958,804 | +2.5% | +0.80% | 1843.60 | - | 0 | 1.37 |
| Dekaf (confluent-first) | 0.71 | - | 1,927,855 | 1,937,488 | +1.9% | +0.54% | 1838.55 | - | 0 | 1.37 |
| Confluent (dekaf-first) | 1.37 | - | 1,128,992 | 1,160,916 | -0.6% | -0.37% | 1076.69 | - | 0 | 1.54 |
| Confluent (confluent-first) | 1.46 | - | 1,058,962 | 1,061,286 | +9.3% | +2.79% | 1009.91 | - | 0 | 1.54 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Batch) (5 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.65 | - | 2,318,841 | 2,325,712 | -0.0% | -0.02% | 2211.42 | - | 0 | 1.52 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Bytes) (5 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.49 | - | 3,592,518 | 3,662,462 | -3.9% | -1.00% | 3426.09 | - | 0 | 1.77 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Batch) (5 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.34 | - | 5,155,787 | 5,180,161 | +0.3% | +0.08% | 4916.94 | - | 0 | 1.74 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Memory & GC statistics — latest run</summary>

| Client | Scenario | Gen0 | Gen1 | Gen2 | Total Allocated | Alloc/msg |
|--------|----------|------|------|------|-----------------|-----------|
| Confluent | Consumer | 3353 | 7 | 0 | 769.68 GB | 2.38 KB |
| Confluent | Consumer | 3144 | 8 | 0 | 721.94 GB | 2.38 KB |
| Confluent | Producer (Fire-and-Forget) | 77360 | 31 | 31 | 436.85 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget) | 72366 | 49 | 13 | 480.16 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget), 3 Brokers | 38194 | 2 | 2 | 182.39 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget), 3 Brokers | 37638 | 10 | 9 | 186.36 GB | 1.20 KB |
| Confluent | Producer (Acks All) | 71447 | 8 | 8 | 339.89 GB | 1.20 KB |
| Confluent | Producer (Acks All) | 80890 | 14 | 6 | 398.30 GB | 1.20 KB |
| Confluent | Producer (Acks All), 3 Brokers | 41872 | 27 | 27 | 267.79 GB | 1.20 KB |
| Confluent | Producer (Acks All), 3 Brokers | 40975 | 43 | 14 | 268.20 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 63138 | 0 | 0 | 301.11 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 66285 | 3 | 3 | 309.12 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 42080 | 48 | 47 | 262.56 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 47063 | 43 | 15 | 273.20 GB | 1.20 KB |
| Confluent | Producer → Consumer Round-Trip Steady State | 6120 | 5 | 5 | 17.56 GB | 953 B |
| Confluent | Producer (Transactional EOS), 3 Brokers | 815 | 2 | 1 | 2.46 GB | 2.07 KB |
| Dekaf | Consumer | 4818 | 19 | 0 | 1093.43 GB | 1.98 KB |
| Dekaf | Consumer | 4807 | 19 | 0 | 1090.37 GB | 1.98 KB |
| Dekaf | Consumer (Batch) | 5780 | 24 | 0 | 1311.58 GB | 1.98 KB |
| Dekaf | Consumer (Raw Bytes) | 2 | 0 | 0 | 86.46 MB | 0 B |
| Dekaf | Consumer (Raw Batch) | 0 | 0 | 0 | 199.54 MB | 0 B |
| Dekaf | Producer (Fire-and-Forget) | 208 | 3 | 2 | 699.71 MB | 2 B |
| Dekaf | Producer (Fire-and-Forget) | 205 | 0 | 0 | 706.60 MB | 2 B |
| Dekaf | Producer (Fire-and-Forget), 3 Brokers | 96 | 2 | 1 | 335.34 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget), 3 Brokers | 87 | 4 | 2 | 347.09 MB | 1 B |
| Dekaf | Producer (Acks All) | 227 | 1 | 1 | 664.17 MB | 2 B |
| Dekaf | Producer (Acks All) | 217 | 0 | 0 | 699.70 MB | 2 B |
| Dekaf | Producer (Acks All), 3 Brokers | 30 | 1 | 1 | 268.77 MB | 1 B |
| Dekaf | Producer (Acks All), 3 Brokers | 41 | 1 | 1 | 242.20 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 234 | 0 | 0 | 723.20 MB | 2 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 228 | 0 | 0 | 712.78 MB | 2 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 29 | 1 | 1 | 234.27 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 46 | 3 | 2 | 250.94 MB | 1 B |
| Dekaf | Producer → Consumer Round-Trip Steady State | 529 | 5 | 3 | 2.81 GB | 153 B |
| Dekaf | Producer (Transactional EOS), 3 Brokers | 13 | 0 | 0 | 130.87 MB | 201 B |
| Dekaf (3conn) | Producer (Fire-and-Forget) | 200 | 1 | 0 | 545.36 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget), 3 Brokers | 82 | 4 | 2 | 347.94 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent) | 197 | 3 | 1 | 533.79 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 72 | 2 | 1 | 290.93 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget) | 176 | 0 | 0 | 515.23 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget), 3 Brokers | 58 | 8 | 3 | 339.59 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent) | 193 | 1 | 1 | 552.52 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 69 | 2 | 1 | 292.49 MB | 1 B |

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
- **Same-VM Pairing**: comparable Dekaf and Confluent scenarios run sequentially inside one job/VM; the fire-and-forget, idempotent and acks=all producer lanes and the 1-broker consumer lane run twice in opposite client orders and publish a geometric-mean aggregate, while other paired lanes alternate order by workflow run number
- **Backpressure Parity**: both producers are bounded to the same 512 MB local buffer (Dekaf BufferMemory, librdkafka queue.buffering.max) and block on a full buffer, so neither client can absorb an unbounded backlog into RAM
- **Consumer Loop Replay**: Consumer tests re-read a pre-seeded topic (seek to beginning when drained) instead of racing a live feeder, so the consumer itself is measured; table headings report the 16KB seed batch size because it amplifies per-batch costs relative to well-batched workloads
- **Delivery Latency Sampling**: 1 in 1000 produced messages is awaited end-to-end to record true broker round-trip latency
- **Adaptive-Connections Row**: the four paired fire-and-forget/idempotent producer lanes also run one Dekaf pass with the library default (adaptive connection scaling enabled, one connection to start), labelled `Dekaf (adaptive)`; like the 3-connection control it is excluded from the headline comparison, which stays pinned to one connection to match Confluent. Both Dekaf-only passes run in a separate job on their own VM, so their Comparison Ratio against the paired lane's Confluent row crosses VMs and is indicative only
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
