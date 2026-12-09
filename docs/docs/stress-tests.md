---
sidebar_position: 14
---

import ComparisonChart, {ComparisonChartGrid} from '@site/src/components/ComparisonChart';

# Stress Test Results

Long-running stress tests comparing sustained performance between Dekaf and Confluent.Kafka under real-world load.

**Last Updated:** 2026-12-09 17:26 UTC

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
  items={[{"label": "Produce — fire-and-forget", "dekaf": 1250680.4221, "confluent": 920358.8469, "dekafDisplay": "1.25M msg/s (1.4×)", "confluentDisplay": "920.36K msg/s"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 956762.4977, "confluent": 706407.1075, "dekafDisplay": "956.76K msg/s (1.4×)", "confluentDisplay": "706.41K msg/s"}, {"label": "Produce — acks=all", "dekaf": 1322444.4669, "confluent": 924465.6029, "dekafDisplay": "1.32M msg/s (1.4×)", "confluentDisplay": "924.47K msg/s"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 847352.2016, "confluent": 660974.1436, "dekafDisplay": "847.35K msg/s (1.3×)", "confluentDisplay": "660.97K msg/s"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 1421295.1363, "confluent": 1318635.8786, "dekafDisplay": "1.42M msg/s (1.1×)", "confluentDisplay": "1.32M msg/s"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 924240.0702, "confluent": 678994.4583, "dekafDisplay": "924.24K msg/s (1.4×)", "confluentDisplay": "678.99K msg/s"}, {"label": "Produce + consume round-trip", "dekaf": 3611598.1825, "confluent": 1727803.0972, "dekafDisplay": "3.61M msg/s (2.1×)", "confluentDisplay": "1.73M msg/s"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 1265.3745, "confluent": 173.9364, "dekafDisplay": "1.27K msg/s (7.3×)", "confluentDisplay": "174 msg/s"}, {"label": "Consume — messages", "dekaf": 1719540.4913, "confluent": 974666.9793, "dekafDisplay": "1.72M msg/s (1.8×)", "confluentDisplay": "974.67K msg/s"}]}
/>

<ComparisonChart
  title="CPU cost per message"
  metric="Median client CPU time"
  description="CPU time needed to deliver one message; shorter bars are better."
  better="lower"
  items={[{"label": "Produce — fire-and-forget", "dekaf": 0.7901, "confluent": 1.928, "dekafDisplay": "0.79 μs/msg (2.4× less)", "confluentDisplay": "1.93 μs/msg"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 1.1913, "confluent": 2.2432, "dekafDisplay": "1.19 μs/msg (1.9× less)", "confluentDisplay": "2.24 μs/msg"}, {"label": "Produce — acks=all", "dekaf": 0.7843, "confluent": 1.8075, "dekafDisplay": "0.78 μs/msg (2.3× less)", "confluentDisplay": "1.81 μs/msg"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 1.2642, "confluent": 2.5704, "dekafDisplay": "1.26 μs/msg (2.0× less)", "confluentDisplay": "2.57 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 0.6983, "confluent": 1.3261, "dekafDisplay": "0.70 μs/msg (1.9× less)", "confluentDisplay": "1.33 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 1.1564, "confluent": 2.5313, "dekafDisplay": "1.16 μs/msg (2.2× less)", "confluentDisplay": "2.53 μs/msg"}, {"label": "Produce + consume round-trip", "dekaf": 0.626, "confluent": 1.5544, "dekafDisplay": "0.63 μs/msg (2.5× less)", "confluentDisplay": "1.55 μs/msg"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 176.3163, "confluent": 201.1422, "dekafDisplay": "176.32 μs/msg (1.1× less)", "confluentDisplay": "201.14 μs/msg"}, {"label": "Consume — messages", "dekaf": 0.7516, "confluent": 1.2075, "dekafDisplay": "0.75 μs/msg (1.6× less)", "confluentDisplay": "1.21 μs/msg"}]}
/>

</ComparisonChartGrid>

| Scenario | Dekaf | Confluent | Throughput | CPU per message |
|---|--:|--:|---|---|
| Produce — fire-and-forget | 1,250,680 msg/s | 920,359 msg/s | 1.4× faster | 2.4× less |
| Produce — fire-and-forget (3 brokers) | 956,762 msg/s | 706,407 msg/s | 1.4× faster | 1.9× less |
| Produce — acks=all | 1,322,444 msg/s | 924,466 msg/s | 1.4× faster | 2.3× less |
| Produce — acks=all (3 brokers) | 847,352 msg/s | 660,974 msg/s | 1.3× faster | 2.0× less |
| Produce — fire-and-forget, idempotent | 1,421,295 msg/s | 1,318,636 msg/s | 1.1× faster | 1.9× less |
| Produce — fire-and-forget, idempotent (3 brokers) | 924,240 msg/s | 678,994 msg/s | 1.4× faster | 2.2× less |
| Produce + consume round-trip | 3,611,598 msg/s | 1,727,803 msg/s | 2.1× faster | 2.5× less |
| Produce — transactional (exactly-once) (3 brokers) | 1,265 msg/s | 174 msg/s | 7.3× faster | 1.1× less |
| Consume — messages | 1,719,540 msg/s | 974,667 msg/s | 1.8× faster | 1.6× less |
| Consume — batches | 1,693,989 msg/s | — | — | — |
| Consume — raw bytes | 4,453,391 msg/s | — | — | — |
| Consume — raw byte batches | 3,998,985 msg/s | — | — | — |

*"On par" means within ±5% — differences that small are run-to-run noise. "CPU per message" compares the client CPU cost of delivering one message; "less" means Dekaf needs less CPU. Rows showing "—" have no Confluent counterpart in this run (for example, batch and raw consume APIs that librdkafka does not expose). The full per-run data is below.*

## Full results

Each section holds the measured per-run data behind the summary: repeated same-VM samples in both client orders, CPU per message and per request, and throughput drift across the run.

<details>
<summary>Producer (Fire-and-Forget) (15 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,250,680 | 1,189,841–1,314,631 | 0.79 | 1.36x |
| Confluent | 2 | 920,359 | 831,754–1,018,402 | 1.93 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (3conn) | 0.79 | 754.25 | 1,705,195 | 1,677,331 | +21.6% | +2.15% | 1626.20 | 1,705,195 | 0 | 1.34 |
| Dekaf (adaptive) | 0.85 | 805.94 | 1,633,864 | 1,547,398 | +1.0% | -0.16% | 1558.17 | 1,633,864 | 0 | 1.39 |
| Dekaf (confluent-first) | 0.75 | 725.66 | 1,318,341 | 1,314,631 | +2.7% | +0.17% | 1257.27 | 1,318,341 | 0 | 0.98 |
| Dekaf (dekaf-first) | 0.83 | 768.47 | 1,193,370 | 1,189,841 | +7.0% | +0.52% | 1138.09 | 1,193,370 | 0 | 0.99 |
| Confluent (confluent-first) | 1.76 | - | 970,670 | 1,018,402 | +9.6% | +1.14% | 925.70 | 970,670 | 0 | 1.71 |
| Confluent (dekaf-first) | 2.09 | - | 839,022 | 831,754 | -1.2% | -0.25% | 800.15 | 839,022 | 0 | 1.76 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget), 3 Brokers (15 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (adaptive) | 1.07 | 937.99 | 1,059,367 | 1,057,930 | -5.8% | -0.56% | 1010.29 | 1,059,367 | 0 | 1.13 |
| Dekaf (3conn) | 1.13 | 970.48 | 991,216 | 985,898 | -5.2% | -0.32% | 945.30 | 991,216 | 0 | 1.12 |
| Dekaf | 1.19 | 1033.53 | 954,005 | 956,762 | -11.1% | -0.98% | 909.81 | 954,005 | 0 | 1.14 |
| Confluent | 2.24 | - | 703,017 | 706,407 | -2.5% | -0.05% | 670.45 | 703,017 | 0 | 1.58 |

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
| Dekaf | 2 | 1,322,444 | 1,319,641–1,325,254 | 0.78 | 1.43x |
| Confluent | 2 | 924,466 | 813,340–1,050,774 | 1.81 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (dekaf-first) | 0.79 | 753.73 | 1,307,016 | 1,325,254 | -7.5% | -0.60% | 1246.47 | 1,307,016 | 0 | 1.03 |
| Dekaf (confluent-first) | 0.78 | 745.96 | 1,314,903 | 1,319,641 | +13.3% | +1.24% | 1253.99 | 1,314,903 | 0 | 1.02 |
| Confluent (dekaf-first) | 1.72 | - | 985,181 | 1,050,774 | +7.6% | +0.80% | 939.54 | 985,181 | 0 | 1.70 |
| Confluent (confluent-first) | 1.89 | - | 906,036 | 813,340 | -4.1% | -0.70% | 864.06 | 906,036 | 0 | 1.71 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Acks All), 3 Brokers (15 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 1.26 | 1176.46 | 854,392 | 847,352 | +0.4% | -0.01% | 814.81 | 854,392 | 0 | 1.08 |
| Confluent | 2.57 | - | 646,702 | 660,974 | +5.2% | +0.78% | 616.74 | 646,702 | 0 | 1.66 |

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
| Dekaf | 2 | 1,421,295 | 1,390,423–1,452,852 | 0.70 | 1.08x |
| Confluent | 2 | 1,318,636 | 1,257,535–1,382,705 | 1.33 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (adaptive) | 0.60 | 595.27 | 2,201,298 | 2,223,234 | -4.1% | -0.54% | 2099.32 | 2,201,298 | 0 | 1.33 |
| Dekaf (3conn) | 0.60 | 588.48 | 2,109,297 | 2,059,439 | +28.3% | +2.66% | 2011.58 | 2,109,297 | 0 | 1.27 |
| Dekaf (confluent-first) | 0.69 | 700.50 | 1,444,070 | 1,452,852 | +2.3% | +0.15% | 1377.17 | 1,444,070 | 0 | 0.99 |
| Dekaf (dekaf-first) | 0.71 | 715.80 | 1,392,183 | 1,390,423 | -0.5% | -0.07% | 1327.69 | 1,392,183 | 0 | 0.99 |
| Confluent (confluent-first) | 1.26 | - | 1,372,512 | 1,382,705 | -0.8% | -0.05% | 1308.93 | 1,372,512 | 0 | 1.73 |
| Confluent (dekaf-first) | 1.39 | - | 1,248,415 | 1,257,535 | +2.8% | +0.35% | 1190.58 | 1,248,415 | 0 | 1.74 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer (Fire-and-Forget, Idempotent), 3 Brokers (15 minutes, 1000B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (adaptive) | 1.13 | 1102.45 | 998,006 | 1,026,317 | -0.1% | +0.07% | 951.77 | 998,006 | 0 | 1.13 |
| Dekaf (3conn) | 1.11 | 1022.64 | 986,068 | 1,009,639 | -6.3% | -0.46% | 940.39 | 986,068 | 0 | 1.10 |
| Dekaf | 1.16 | 1066.74 | 911,526 | 924,240 | -6.5% | -0.62% | 869.30 | 911,526 | 0 | 1.05 |
| Confluent | 2.53 | - | 659,530 | 678,994 | -15.1% | -1.32% | 628.98 | 659,530 | 0 | 1.67 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer → Consumer Round-Trip Steady State (15 minutes, 128B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.63 | 2414.21 | 1,819,242 | 3,611,598 | +59.7% | +955.66% | 222.08 | 1,819,242 | 0 | 1.14 |
| Confluent | 1.55 | - | 125,575 | 1,727,803 | +18.7% | +154.47% | 15.33 | 125,575 | 0 | 0.20 |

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
| Dekaf | 176.32 | 176.32 | 946 | 1,265 | -0.9% | -0.09% | 0.90 | 1,262 | 0 | 0.22 |
| Confluent | 201.14 | - | 130 | 174 | +2.8% | +0.29% | 0.12 | 174 | 0 | 0.03 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

### Transaction Verification

| Client | Accepted | Committed | Aborted | Delivered | Duplicates | Shortfall | Aborted leaks | Unexpected | Missing sentinels | Status |
|--------|----------|-----------|---------|-----------|------------|-----------|---------------|------------|-------------------|--------|
| Confluent | 156,200 | 117,200 | 39,000 | 117,200 | 0 | 0 | 0 | 0 | 0 | PASS |
| Dekaf | 1,135,800 | 851,900 | 283,900 | 851,900 | 0 | 0 | 0 | 0 | 0 | PASS |

<details>
<summary>Consumer (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.75 | - | 1,725,708 | 1,719,540 | -1.1% | -0.13% | 1645.76 | - | 0 | 1.30 |
| Confluent | 1.21 | - | 971,421 | 974,667 | +3.8% | +0.45% | 926.42 | - | 0 | 1.17 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Batch) (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.84 | - | 1,702,181 | 1,693,989 | -14.6% | -1.09% | 1623.33 | - | 0 | 1.43 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Bytes) (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.33 | - | 4,471,427 | 4,453,391 | +1.4% | +0.06% | 4264.28 | - | 0 | 1.45 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Batch) (15 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.37 | - | 4,077,805 | 3,998,985 | -0.8% | -0.02% | 3888.90 | - | 0 | 1.50 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Memory & GC statistics — latest run</summary>

| Client | Scenario | Gen0 | Gen1 | Gen2 | Total Allocated | Alloc/msg |
|--------|----------|------|------|------|-----------------|-----------|
| Confluent | Consumer | 17186 | 78 | 0 | 1986.82 GB | 2.38 KB |
| Confluent | Producer (Fire-and-Forget) | 158241 | 0 | 0 | 1048.55 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget) | 160577 | 0 | 0 | 906.25 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget), 3 Brokers | 124683 | 0 | 0 | 759.45 GB | 1.26 KB |
| Confluent | Producer (Acks All) | 158462 | 0 | 0 | 978.55 GB | 1.26 KB |
| Confluent | Producer (Acks All) | 182463 | 0 | 0 | 1064.26 GB | 1.26 KB |
| Confluent | Producer (Acks All), 3 Brokers | 103188 | 0 | 0 | 698.61 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 229697 | 0 | 0 | 1348.63 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 215380 | 0 | 0 | 1482.35 GB | 1.26 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 120079 | 0 | 0 | 712.48 GB | 1.26 KB |
| Confluent | Producer → Consumer Round-Trip Steady State | 6267 | 6 | 6 | 17.56 GB | 953 B |
| Confluent | Producer (Transactional EOS), 3 Brokers | 120 | 1 | 0 | 346.90 MB | 2.27 KB |
| Dekaf | Consumer | 25669 | 61 | 0 | 2928.16 GB | 1.98 KB |
| Dekaf | Consumer (Batch) | 75855 | 0 | 0 | 2888.61 GB | 1.98 KB |
| Dekaf | Consumer (Raw Bytes) | 14 | 3 | 0 | 569.03 MB | 0 B |
| Dekaf | Consumer (Raw Batch) | 25 | 0 | 0 | 989.27 MB | 0 B |
| Dekaf | Producer (Fire-and-Forget) | 189 | 1 | 1 | 786.93 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget) | 157 | 0 | 0 | 723.83 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget), 3 Brokers | 158 | 3 | 1 | 621.62 MB | 1 B |
| Dekaf | Producer (Acks All) | 197 | 1 | 1 | 784.37 MB | 1 B |
| Dekaf | Producer (Acks All) | 202 | 1 | 1 | 782.82 MB | 1 B |
| Dekaf | Producer (Acks All), 3 Brokers | 127 | 1 | 1 | 538.90 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 208 | 0 | 0 | 785.33 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 201 | 1 | 1 | 809.05 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 134 | 1 | 1 | 575.27 MB | 1 B |
| Dekaf | Producer → Consumer Round-Trip Steady State | 1032 | 3 | 1 | 2.81 GB | 153 B |
| Dekaf | Producer (Transactional EOS), 3 Brokers | 108 | 1 | 1 | 482.07 MB | 445 B |
| Dekaf (3conn) | Producer (Fire-and-Forget) | 256 | 1 | 0 | 1010.95 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget), 3 Brokers | 181 | 1 | 1 | 755.18 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent) | 319 | 0 | 0 | 1.27 GB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 162 | 2 | 1 | 657.50 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget) | 319 | 6 | 1 | 998.35 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget), 3 Brokers | 170 | 1 | 1 | 779.61 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent) | 311 | 0 | 0 | 1.30 GB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 139 | 1 | 1 | 626.49 MB | 1 B |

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
