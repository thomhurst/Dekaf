---
sidebar_position: 14
---

import ComparisonChart, {ComparisonChartGrid} from '@site/src/components/ComparisonChart';

# Stress Test Results

Long-running stress tests comparing sustained performance between Dekaf and Confluent.Kafka under real-world load.

**Last Updated:** 2026-12-11 22:38 UTC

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
  items={[{"label": "Produce — fire-and-forget", "dekaf": 1533348.07, "confluent": 1090494.3949, "dekafDisplay": "1.53M msg/s (1.4×)", "confluentDisplay": "1.09M msg/s"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 1213927.6142, "confluent": 856305.875, "dekafDisplay": "1.21M msg/s (1.4×)", "confluentDisplay": "856.31K msg/s"}, {"label": "Produce — acks=all", "dekaf": 1509015.2329, "confluent": 862043.5131, "dekafDisplay": "1.51M msg/s (1.8×)", "confluentDisplay": "862.04K msg/s"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 1198443.6907, "confluent": 803765.2335, "dekafDisplay": "1.20M msg/s (1.5×)", "confluentDisplay": "803.77K msg/s"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 1194016.1921, "confluent": 854358.9843, "dekafDisplay": "1.19M msg/s (1.4×)", "confluentDisplay": "854.36K msg/s"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 1245365.0733, "confluent": 823018.8951, "dekafDisplay": "1.25M msg/s (1.5×)", "confluentDisplay": "823.02K msg/s"}, {"label": "Produce + consume round-trip", "dekaf": 1699237.3594, "confluent": 645126.0346, "dekafDisplay": "1.70M msg/s (2.6×)", "confluentDisplay": "645.13K msg/s"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 16099.1806, "confluent": 4297.2236, "dekafDisplay": "16.10K msg/s (3.7×)", "confluentDisplay": "4.30K msg/s"}, {"label": "Consume — messages", "dekaf": 1814807.7602, "confluent": 926327.3358, "dekafDisplay": "1.81M msg/s (2.0×)", "confluentDisplay": "926.33K msg/s"}]}
/>

<ComparisonChart
  title="CPU cost per message"
  metric="Median client CPU time"
  description="CPU time needed to deliver one message; shorter bars are better."
  better="lower"
  items={[{"label": "Produce — fire-and-forget", "dekaf": 0.8384, "confluent": 1.7495, "dekafDisplay": "0.84 μs/msg (2.1× less)", "confluentDisplay": "1.75 μs/msg"}, {"label": "Produce — fire-and-forget (3 brokers)", "dekaf": 1.0245, "confluent": 2.0786, "dekafDisplay": "1.02 μs/msg (2.0× less)", "confluentDisplay": "2.08 μs/msg"}, {"label": "Produce — acks=all", "dekaf": 0.8461, "confluent": 2.2237, "dekafDisplay": "0.85 μs/msg (2.6× less)", "confluentDisplay": "2.22 μs/msg"}, {"label": "Produce — acks=all (3 brokers)", "dekaf": 1.1539, "confluent": 2.4769, "dekafDisplay": "1.15 μs/msg (2.1× less)", "confluentDisplay": "2.48 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent", "dekaf": 0.8221, "confluent": 2.2619, "dekafDisplay": "0.82 μs/msg (2.8× less)", "confluentDisplay": "2.26 μs/msg"}, {"label": "Produce — fire-and-forget, idempotent (3 brokers)", "dekaf": 1.0339, "confluent": 2.3188, "dekafDisplay": "1.03 μs/msg (2.2× less)", "confluentDisplay": "2.32 μs/msg"}, {"label": "Produce + consume round-trip", "dekaf": 0.7446, "confluent": 1.7956, "dekafDisplay": "0.74 μs/msg (2.4× less)", "confluentDisplay": "1.80 μs/msg"}, {"label": "Produce — transactional (exactly-once) (3 brokers)", "dekaf": 19.1098, "confluent": 15.7426, "dekafDisplay": "19.11 μs/msg (0.8× less)", "confluentDisplay": "15.74 μs/msg"}, {"label": "Consume — messages", "dekaf": 0.7975, "confluent": 1.7272, "dekafDisplay": "0.80 μs/msg (2.2× less)", "confluentDisplay": "1.73 μs/msg"}]}
/>

</ComparisonChartGrid>

| Scenario | Dekaf | Confluent | Throughput | CPU per message |
|---|--:|--:|---|---|
| Produce — fire-and-forget | 1,533,348 msg/s | 1,090,494 msg/s | 1.4× faster | 2.1× less |
| Produce — fire-and-forget (3 brokers) | 1,213,928 msg/s | 856,306 msg/s | 1.4× faster | 2.0× less |
| Produce — acks=all | 1,509,015 msg/s | 862,044 msg/s | 1.8× faster | 2.6× less |
| Produce — acks=all (3 brokers) | 1,198,444 msg/s | 803,765 msg/s | 1.5× faster | 2.1× less |
| Produce — fire-and-forget, idempotent | 1,194,016 msg/s | 854,359 msg/s | 1.4× faster | 2.8× less |
| Produce — fire-and-forget, idempotent (3 brokers) | 1,245,365 msg/s | 823,019 msg/s | 1.5× faster | 2.2× less |
| Produce + consume round-trip | 1,699,237 msg/s | 645,126 msg/s | 2.6× faster | 2.4× less |
| Produce — transactional (exactly-once) (3 brokers) | 16,099 msg/s | 4,297 msg/s | 3.7× faster | 1.2× more |
| Consume — messages | 1,814,808 msg/s | 926,327 msg/s | 2.0× faster | 2.2× less |
| Consume — batches | 2,291,176 msg/s | — | — | — |
| Consume — raw bytes | 5,028,370 msg/s | — | — | — |
| Consume — raw byte batches | 5,047,528 msg/s | — | — | — |

*"On par" means within ±5% — differences that small are run-to-run noise. "CPU per message" compares the client CPU cost of delivering one message; "less" means Dekaf needs less CPU. Rows showing "—" have no Confluent counterpart in this run (for example, batch and raw consume APIs that librdkafka does not expose). The full per-run data is below.*

## Full results

Each section holds the measured per-run data behind the summary: repeated same-VM samples in both client orders, CPU per message and per request, and throughput drift across the run.

<details>
<summary>Producer (Fire-and-Forget) (5 minutes, 1000B messages)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,533,348 | 1,524,971–1,541,772 | 0.84 | 1.41x |
| Confluent | 2 | 1,090,494 | 1,078,303–1,102,824 | 1.75 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores | Host CPU |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|----------|
| Dekaf (3conn) | 0.74 | 706.37 | 1,943,191 | 1,987,528 | -15.2% | -3.59% | 1853.17 | 1,943,191 | 0 | 1.44 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Dekaf (adaptive) | 0.79 | 738.32 | 1,751,177 | 1,714,704 | +2.1% | +1.42% | 1670.05 | 1,751,177 | 0 | 1.39 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Dekaf (dekaf-first) | 0.83 | 814.19 | 1,529,545 | 1,541,772 | -2.4% | -0.52% | 1458.69 | 1,529,545 | 0 | 1.27 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Dekaf (confluent-first) | 0.84 | 815.21 | 1,514,039 | 1,524,971 | -1.8% | -0.65% | 1443.90 | 1,514,039 | 0 | 1.28 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (variants control) | 1.69 | - | 1,137,359 | 1,281,472 | +16.6% | +7.32% | 1084.67 | 1,137,359 | 0 | 1.92 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Confluent (confluent-first) | 1.72 | - | 1,119,414 | 1,102,824 | -0.6% | -0.28% | 1067.56 | 1,119,414 | 0 | 1.92 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (dekaf-first) | 1.78 | - | 1,089,754 | 1,078,303 | -2.0% | -0.63% | 1039.27 | 1,089,754 | 0 | 1.94 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |

*⚠️ These rows ran on different host CPUs. Throughput and CPU differences between rows on different hosts reflect hardware as well as the client; Comparison Ratio compares each row only with the Confluent control from its own job and VM.*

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
| Dekaf | 2 | 1,213,928 | 1,148,931–1,282,601 | 1.02 | 1.42x |
| Confluent | 2 | 856,306 | 839,460–873,490 | 2.08 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores | Host CPU |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|----------|
| Dekaf (adaptive) | 1.01 | 873.92 | 1,306,875 | 1,302,611 | -0.8% | -0.27% | 1246.33 | 1,306,875 | 0 | 1.32 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Dekaf (confluent-first) | 0.97 | 840.19 | 1,271,231 | 1,282,601 | -7.6% | -1.92% | 1212.34 | 1,271,231 | 0 | 1.23 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Dekaf (3conn) | 1.03 | 876.34 | 1,248,498 | 1,247,509 | +4.9% | +1.45% | 1190.66 | 1,248,498 | 0 | 1.28 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Dekaf (dekaf-first) | 1.08 | 905.62 | 1,147,958 | 1,148,931 | +2.2% | +0.60% | 1094.78 | 1,147,958 | 0 | 1.24 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Confluent (variants control) | 2.13 | - | 922,774 | 880,777 | +4.4% | +1.23% | 880.03 | 922,774 | 0 | 1.96 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (dekaf-first) | 2.08 | - | 934,314 | 873,490 | +17.1% | +3.81% | 891.03 | 934,314 | 0 | 1.95 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Confluent (confluent-first) | 2.07 | - | 931,970 | 839,460 | +6.0% | +1.69% | 888.80 | 931,970 | 0 | 1.93 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |

*⚠️ These rows ran on different host CPUs. Throughput and CPU differences between rows on different hosts reflect hardware as well as the client; Comparison Ratio compares each row only with the Confluent control from its own job and VM.*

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
| Dekaf | 2 | 1,509,015 | 1,422,310–1,601,006 | 0.85 | 1.75x |
| Confluent | 2 | 862,044 | 859,704–864,389 | 2.22 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (confluent-first) | 0.86 | 840.65 | 1,586,046 | 1,601,006 | -4.9% | -1.17% | 1512.57 | 1,586,046 | 0 | 1.36 |
| Dekaf (dekaf-first) | 0.84 | 798.09 | 1,416,473 | 1,422,310 | -0.6% | -0.19% | 1350.85 | 1,416,473 | 0 | 1.18 |
| Confluent (confluent-first) | 2.20 | - | 872,109 | 864,389 | -0.3% | -0.24% | 831.71 | 872,109 | 0 | 1.92 |
| Confluent (dekaf-first) | 2.24 | - | 865,458 | 859,704 | -1.0% | -0.15% | 825.37 | 865,458 | 0 | 1.94 |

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
| Dekaf | 2 | 1,198,444 | 1,188,040–1,208,938 | 1.15 | 1.49x |
| Confluent | 2 | 803,765 | 803,731–803,799 | 2.48 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (dekaf-first) | 1.08 | 1045.41 | 1,193,816 | 1,208,938 | -5.0% | -1.44% | 1138.51 | 1,193,816 | 0 | 1.29 |
| Dekaf (confluent-first) | 1.23 | 1235.73 | 1,180,375 | 1,188,040 | -3.3% | -0.93% | 1125.69 | 1,180,375 | 0 | 1.45 |
| Confluent (dekaf-first) | 2.49 | - | 809,150 | 803,799 | +0.5% | +0.11% | 771.67 | 809,150 | 0 | 2.01 |
| Confluent (confluent-first) | 2.47 | - | 812,462 | 803,731 | +0.1% | -0.06% | 774.82 | 812,462 | 0 | 2.01 |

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
| Dekaf | 2 | 1,194,016 | 1,193,689–1,194,343 | 0.82 | 1.40x |
| Confluent | 2 | 854,359 | 849,514–859,231 | 2.26 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores | Host CPU |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|----------|
| Dekaf (adaptive) | 0.77 | 726.68 | 1,820,617 | 1,775,966 | -10.6% | -2.78% | 1736.28 | 1,820,617 | 0 | 1.41 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Dekaf (3conn) | 0.80 | 744.03 | 1,693,095 | 1,606,835 | +30.4% | +8.83% | 1614.66 | 1,693,095 | 0 | 1.36 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Dekaf (dekaf-first) | 0.82 | 682.48 | 1,204,246 | 1,194,343 | -0.7% | -0.21% | 1148.46 | 1,204,246 | 0 | 0.99 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Dekaf (confluent-first) | 0.83 | 687.20 | 1,196,649 | 1,193,689 | +0.3% | +0.05% | 1141.21 | 1,196,649 | 0 | 0.99 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (variants control) | 1.64 | - | 1,163,557 | 1,184,805 | +3.4% | +0.46% | 1109.65 | 1,163,557 | 0 | 1.90 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Confluent (dekaf-first) | 2.25 | - | 865,109 | 859,231 | +1.7% | +0.43% | 825.03 | 865,109 | 0 | 1.94 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (confluent-first) | 2.28 | - | 858,151 | 849,514 | +0.5% | +0.09% | 818.40 | 858,151 | 0 | 1.95 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |

*⚠️ These rows ran on different host CPUs. Throughput and CPU differences between rows on different hosts reflect hardware as well as the client; Comparison Ratio compares each row only with the Confluent control from its own job and VM.*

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
| Dekaf | 2 | 1,245,365 | 1,226,708–1,264,305 | 1.03 | 1.51x |
| Confluent | 2 | 823,019 | 818,858–827,201 | 2.32 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores | Host CPU |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|----------|
| Dekaf (3conn) | 1.16 | 1127.18 | 1,343,619 | 1,347,687 | -0.5% | -0.16% | 1281.37 | 1,343,619 | 0 | 1.56 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Dekaf (adaptive) | 1.13 | 1092.71 | 1,335,101 | 1,337,144 | -1.4% | -0.26% | 1273.25 | 1,335,101 | 0 | 1.51 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |
| Dekaf (dekaf-first) | 1.01 | 988.08 | 1,262,171 | 1,264,305 | -0.3% | -0.34% | 1203.70 | 1,262,171 | 0 | 1.27 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Dekaf (confluent-first) | 1.06 | 1049.38 | 1,220,467 | 1,226,708 | +0.1% | +0.02% | 1163.93 | 1,220,467 | 0 | 1.29 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (confluent-first) | 2.30 | - | 858,066 | 827,201 | +5.6% | +1.27% | 818.32 | 858,066 | 0 | 1.97 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (dekaf-first) | 2.34 | - | 853,139 | 818,858 | -2.1% | -0.56% | 813.62 | 853,139 | 0 | 2.00 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 98304K) |
| Confluent (variants control) | 2.41 | - | 832,908 | 802,390 | +3.6% | +0.79% | 794.32 | 832,908 | 0 | 2.01 | AMD Ryzen 9 7950X3D 16-Core Processor (L3 32768K) |

*⚠️ These rows ran on different host CPUs. Throughput and CPU differences between rows on different hosts reflect hardware as well as the client; Comparison Ratio compares each row only with the Confluent control from its own job and VM.*

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

<details>
<summary>Producer → Consumer Round-Trip Steady State (up to 60s producer window, 128B messages)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.74 | 2695.15 | 1,699,237 | - | - | - | 207.43 | 1,699,237 | 0 | 1.27 |
| Confluent | 1.80 | - | 645,126 | - | - | - | 78.75 | 645,126 | 0 | 1.16 |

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
| Dekaf | 19.11 | 636.81 | 12,011 | 16,099 | +2.4% | +0.93% | 11.45 | 16,015 | 0 | 0.31 |
| Confluent | 15.74 | - | 3,183 | 4,297 | +7.0% | +1.68% | 3.04 | 4,244 | 0 | 0.07 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

*Messages/sec counts broker-confirmed deliveries (end-offset delta). Accepted msg/s is the client-side append rate — a large gap means messages were buffered or dropped without ever reaching the broker.*

</details>

### Transaction Verification

| Client | Accepted | Committed | Aborted | Delivered | Duplicates | Shortfall | Aborted leaks | Unexpected | Missing sentinels | Status |
|--------|----------|-----------|---------|-----------|------------|-----------|---------------|------------|-------------------|--------|
| Confluent | 1,273,100 | 954,900 | 318,200 | 954,900 | 0 | 0 | 0 | 0 | 0 | PASS |
| Dekaf | 3,700,400 | 2,775,300 | 925,100 | 2,775,300 | 0 | 0 | 0 | 0 | 0 | PASS |

<details>
<summary>Consumer (5 minutes, 1000B messages, 16,384B seed batches)</summary>

**Order-Balanced Aggregate**

| Client | Samples | Geomean comparison msg/s | Sample range | Median CPU μs/msg | Comparison Ratio |
|--------|--------:|--------------------------:|--------------|------------------:|-----------------:|
| Dekaf | 2 | 1,814,808 | 1,742,573–1,890,037 | 0.80 | 1.96x |
| Confluent | 2 | 926,327 | 900,404–952,997 | 1.73 | 1.00x |

*The aggregate uses the geometric mean across balanced same-VM samples run in both `dekaf-first` and `confluent-first` order. Raw ordered samples remain below.*

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf (confluent-first) | 0.76 | - | 1,879,261 | 1,890,037 | -12.8% | -3.08% | 1792.20 | - | 0 | 1.42 |
| Dekaf (dekaf-first) | 0.84 | - | 1,744,728 | 1,742,573 | +2.6% | +0.54% | 1663.90 | - | 0 | 1.46 |
| Confluent (confluent-first) | 1.68 | - | 954,261 | 952,997 | +3.4% | +0.74% | 910.05 | - | 0 | 1.60 |
| Confluent (dekaf-first) | 1.77 | - | 915,382 | 900,404 | +1.4% | +0.37% | 872.98 | - | 0 | 1.62 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Batch) (5 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.67 | - | 2,229,800 | 2,291,176 | -12.7% | -3.25% | 2126.50 | - | 0 | 1.49 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Bytes) (5 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.37 | - | 5,013,205 | 5,028,370 | +0.0% | -0.12% | 4780.96 | - | 0 | 1.88 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Consumer (Raw Batch) (5 minutes, 1000B messages, 16,384B seed batches)</summary>

| Client | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores |
|--------|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|
| Dekaf | 0.36 | - | 4,955,785 | 5,047,528 | +1.2% | +0.32% | 4726.20 | - | 0 | 1.79 |

*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*

*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*

*Drift compares last-third with first-third average throughput. Slope is the normalized least-squares trend; steady-state below 85% of peak or slope below -1%/min fails the regression gate.*

</details>

<details>
<summary>Memory & GC statistics — latest run</summary>

| Client | Scenario | Gen0 | Gen1 | Gen2 | Total Allocated | Alloc/msg |
|--------|----------|------|------|------|-----------------|-----------|
| Confluent | Consumer | 8547 | 31 | 0 | 650.57 GB | 2.38 KB |
| Confluent | Consumer | 8198 | 29 | 0 | 624.06 GB | 2.38 KB |
| Confluent | Producer (Fire-and-Forget) | 80465 | 7 | 6 | 385.63 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget) | 78735 | 56 | 8 | 375.40 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget), 3 Brokers | 65742 | 30 | 18 | 321.85 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget), 3 Brokers | 65151 | 36 | 26 | 321.05 GB | 1.20 KB |
| Confluent | Producer (Acks All) | 63650 | 44 | 6 | 298.14 GB | 1.20 KB |
| Confluent | Producer (Acks All) | 64205 | 0 | 0 | 300.42 GB | 1.20 KB |
| Confluent | Producer (Acks All), 3 Brokers | 44411 | 68 | 47 | 278.72 GB | 1.20 KB |
| Confluent | Producer (Acks All), 3 Brokers | 39943 | 76 | 53 | 279.87 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 64444 | 80 | 0 | 298.02 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent) | 62276 | 0 | 0 | 295.62 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 61882 | 5 | 4 | 293.89 GB | 1.20 KB |
| Confluent | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 61100 | 10 | 8 | 295.60 GB | 1.20 KB |
| Confluent | Producer → Consumer Round-Trip Steady State | 6194 | 2 | 2 | 17.56 GB | 953 B |
| Confluent | Producer (Transactional EOS), 3 Brokers | 735 | 13 | 4 | 2.52 GB | 2.08 KB |
| Confluent (variants control) | Producer (Fire-and-Forget) | 65849 | 23 | 6 | 391.78 GB | 1.20 KB |
| Confluent (variants control) | Producer (Fire-and-Forget), 3 Brokers | 62285 | 36 | 20 | 317.88 GB | 1.20 KB |
| Confluent (variants control) | Producer (Fire-and-Forget, Idempotent) | 74951 | 57 | 31 | 400.82 GB | 1.20 KB |
| Confluent (variants control) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 55744 | 34 | 22 | 286.93 GB | 1.20 KB |
| Dekaf | Consumer | 14057 | 95 | 0 | 1062.93 GB | 1.98 KB |
| Dekaf | Consumer | 13051 | 88 | 0 | 986.69 GB | 1.98 KB |
| Dekaf | Consumer (Batch) | 5551 | 16 | 0 | 1261.26 GB | 1.98 KB |
| Dekaf | Consumer (Raw Bytes) | 0 | 0 | 0 | 60.35 MB | 0 B |
| Dekaf | Consumer (Raw Batch) | 2 | 0 | 0 | 166.96 MB | 0 B |
| Dekaf | Producer (Fire-and-Forget) | 264 | 1 | 1 | 674.01 MB | 2 B |
| Dekaf | Producer (Fire-and-Forget) | 273 | 0 | 0 | 682.97 MB | 2 B |
| Dekaf | Producer (Fire-and-Forget), 3 Brokers | 93 | 4 | 2 | 318.71 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget), 3 Brokers | 134 | 3 | 1 | 350.02 MB | 1 B |
| Dekaf | Producer (Acks All) | 233 | 0 | 0 | 618.42 MB | 2 B |
| Dekaf | Producer (Acks All) | 286 | 2 | 1 | 717.64 MB | 2 B |
| Dekaf | Producer (Acks All), 3 Brokers | 123 | 2 | 1 | 358.13 MB | 1 B |
| Dekaf | Producer (Acks All), 3 Brokers | 178 | 1 | 1 | 459.53 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 141 | 0 | 0 | 357.14 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent) | 128 | 1 | 1 | 356.18 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 143 | 1 | 1 | 394.72 MB | 1 B |
| Dekaf | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 166 | 3 | 1 | 434.42 MB | 1 B |
| Dekaf | Producer → Consumer Round-Trip Steady State | 1038 | 5 | 1 | 2.81 GB | 153 B |
| Dekaf | Producer (Transactional EOS), 3 Brokers | 175 | 4 | 3 | 861.02 MB | 244 B |
| Dekaf (3conn) | Producer (Fire-and-Forget) | 166 | 0 | 0 | 440.34 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget), 3 Brokers | 115 | 5 | 2 | 406.52 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent) | 158 | 2 | 0 | 404.24 MB | 1 B |
| Dekaf (3conn) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 86 | 6 | 4 | 431.12 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget) | 162 | 4 | 1 | 414.08 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget), 3 Brokers | 97 | 0 | 0 | 395.85 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent) | 76 | 1 | 1 | 418.19 MB | 1 B |
| Dekaf (adaptive) | Producer (Fire-and-Forget, Idempotent), 3 Brokers | 90 | 3 | 2 | 380.37 MB | 1 B |

*Confluent.Kafka uses native librdkafka; .NET GC allocation counters exclude unmanaged allocations.*

</details>

---

## About These Tests

Stress tests measure sustained performance over extended periods against real Kafka brokers, with both clients paired on the same VM for a fair comparison.

<details>
<summary>Methodology — how these numbers are produced</summary>

- **Real Kafka**: Tests run against actual Apache Kafka instances
- **CPU Isolation**: Brokers are pinned to dedicated cores and the client under test to one hardware thread on each of its own cores, with the SMT siblings outside both the client and broker CPU sets, so the client — not the broker — is the measured bottleneck and no two client or broker threads share a client core; Docker's daemons run on the broker cores
- **Host Networking**: every broker runs on the host network, so no bridge or Docker port proxy sits between client and broker
- **RAM-backed Broker Logs**: Kafka log dirs are mounted on tmpfs so disk I/O never caps broker ingestion
- **Delivered Throughput**: producer tables report broker-confirmed throughput, measured as the end-offset delta across all partitions — not the client-side append rate, which can run far ahead of what the broker ever accepts
- **Median Interval Throughput**: table order and comparison ratios use median sampled client-side msg/s when available, which is less sensitive to short late-run stalls than the whole-run mean
- **Same-VM Pairing**: comparable Dekaf and Confluent scenarios run sequentially inside one job/VM; the fire-and-forget, idempotent and acks=all producer lanes and the 1-broker consumer lane run twice in opposite client orders and publish a geometric-mean aggregate, while other paired lanes alternate order by workflow run number
- **Instrumentation Parity**: paired Dekaf/Confluent samples run Dekaf without its delivery diagnostics, whose per-batch tracing Confluent has no counterpart for; Dekaf-only runs (manual single-client dispatches, variants, A-B-A, profiling and the outbox lane) keep them
- **Backpressure Parity**: both producers are bounded to the same 512 MB local buffer (Dekaf BufferMemory, librdkafka queue.buffering.max) and block on a full buffer, so neither client can absorb an unbounded backlog into RAM
- **Consumer Loop Replay**: Consumer tests re-read a pre-seeded topic (seek to beginning when drained) instead of racing a live feeder, so the consumer itself is measured; table headings report the 16KB seed batch size because it amplifies per-batch costs relative to well-batched workloads
- **Delivery Latency Sampling**: 1 in 1000 produced messages is awaited end-to-end to record true broker round-trip latency
- **Adaptive-Connections Row**: the four paired fire-and-forget/idempotent producer lanes also run one Dekaf pass with the library default (adaptive connection scaling enabled, one connection to start), labelled `Dekaf (adaptive)`; like the 3-connection control it is excluded from the headline comparison, which stays pinned to one connection to match Confluent. Both Dekaf-only passes run in a separate job on their own VM together with a `Confluent (variants control)` pass, and their Comparison Ratio uses that same-VM control; when the two VMs have different CPUs the table also names each row's host CPU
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
