---
sidebar_position: 13
---

import ComparisonChart, {ComparisonChartGrid} from '@site/src/components/ComparisonChart';

# Benchmark Results

How Dekaf compares to Confluent.Kafka, measured with BenchmarkDotNet on GitHub Actions and refreshed on demand from main.

**Last Updated:** 2026-12-11 21:48 UTC

## At a glance

Each scenario is the median Dekaf-vs-Confluent result over the last 10 benchmark runs (both clients measured on the same runner), aggregated across its parameter configurations. Memory compares heap allocations per operation from the latest run.

The charts use the representative high-load parameter set from the latest run and show its measured values. Multipliers in brackets are calculated from those displayed figures; the table below summarizes the broader cross-run range.

:::note Reading producer results
The `linger=0` scenario is the matched client comparison. The `linger=5 ms` scenario intentionally measures each client's app-limited batching policy and should not be read as general producer throughput. Legacy serial-awaited rows, when present, send a sole Dekaf record immediately while Confluent applies the configured linger; the old benchmark's unused `BatchSize` parameter also duplicated each payload result. Legacy batch and fire-and-forget rows, when present, use `acks=all` with idempotence for Dekaf and `acks=leader` without idempotence for Confluent.
:::

<ComparisonChartGrid>

<ComparisonChart
  title="Execution time"
  metric="Latest run · representative high-load case"
  description="Measured time per benchmark operation; shorter bars are better."
  better="lower"
  items={[{"label": "Produce — serial awaited (linger=0)", "note": "1000 B", "dekaf": 275.1, "confluent": 316.1, "dekafDisplay": "275.10 μs (1.1× faster)", "confluentDisplay": "316.10 μs"}, {"label": "Produce — serial awaited (linger=5 ms)", "note": "1000 B", "dekaf": 278.8, "confluent": 5472.4, "dekafDisplay": "278.80 μs (20× faster)", "confluentDisplay": "5.47 ms"}, {"label": "Produce — batches (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 11950.9, "confluent": 11651.1, "dekafDisplay": "11.95 ms (1.0× slower)", "confluentDisplay": "11.65 ms"}, {"label": "Produce — fire-and-forget (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 7917.0, "confluent": 10686.9, "dekafDisplay": "7.92 ms (1.3× faster)", "confluentDisplay": "10.69 ms"}, {"label": "Consume — drain a topic", "note": "1000 B · 1000 messages", "dekaf": 822.1, "confluent": 943.83, "dekafDisplay": "822.10 μs (1.1× faster)", "confluentDisplay": "943.83 μs"}, {"label": "Consume — poll a single message", "note": "1000 B", "dekaf": 0.767, "confluent": 3.2161, "dekafDisplay": "767.0 ns (4.2× faster)", "confluentDisplay": "3.22 μs"}]}
/>

<ComparisonChart
  title="Managed allocations"
  metric="Latest run · bytes per operation"
  description="Managed heap bytes allocated per operation; shorter bars are better."
  better="lower"
  items={[{"label": "Produce — serial awaited (linger=0)", "note": "1000 B", "dekaf": 288.0, "confluent": 1977.0, "dekafDisplay": "288 B (6.9× less)", "confluentDisplay": "1.93 KB"}, {"label": "Produce — serial awaited (linger=5 ms)", "note": "1000 B", "dekaf": 288.0, "confluent": 1992.0, "dekafDisplay": "288 B (6.9× less)", "confluentDisplay": "1.95 KB"}, {"label": "Produce — batches (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 50507.0, "confluent": 1944700.0, "dekafDisplay": "49.32 KB (39× less)", "confluentDisplay": "1.85 MB"}, {"label": "Produce — fire-and-forget (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 547.0, "confluent": 1213239.0, "dekafDisplay": "547 B (2218× less)", "confluentDisplay": "1.16 MB"}, {"label": "Consume — drain a topic", "note": "1000 B · 1000 messages", "dekaf": 2064988.16, "confluent": 2465392.64, "dekafDisplay": "1.97 MB (1.2× less)", "confluentDisplay": "2.35 MB"}, {"label": "Consume — poll a single message", "note": "1000 B", "dekaf": 2071.0, "confluent": 2454.0, "dekafDisplay": "2.02 KB (1.2× less)", "confluentDisplay": "2.40 KB"}]}
/>

</ComparisonChartGrid>

| Scenario | Speed vs Confluent | Memory vs Confluent | Confidence |
|---|---|---|---|
| Produce — serial awaited (linger=0) | 1.2× faster | 4.8× less | Stable |
| Produce — serial awaited (linger=5 ms) | 27×–28× faster | 5.0× less | ⚠ Noisy |
| Produce — batches (acks=all, idempotent) | on par to 2.3× faster | 25× less | Stable |
| Produce — fire-and-forget (acks=all, idempotent) | on par to 1.5× faster | zero allocations | Mixed |
| Consume — drain a topic | 1.4× slower to 1.3× faster | 1.6× less | ⚠ Noisy |
| Consume — poll a single message | 3.8×–10× faster | 1.6× less | ⚠ Noisy |

"On par" means within ±20% — differences that small are runner noise. A range means the result depends on message or batch size; the per-parameter tables below have the detail.

## Full results

<details>
<summary>Cross-run comparison — last 10 runs, per parameter set</summary>

Each ratio pairs Dekaf and Confluent means from the same runner, then reports the median across recent comparable runs. Lower is better; `< 1.0` means Dekaf is faster.

Rows with run spread above 30% are marked low-confidence. Run spread is `(maximum ratio - minimum ratio) / median ratio`.

| Benchmark | Parameters | Runs | Median Ratio | Ratio Range | Run Spread | Confidence |
|---|---|---:|---:|---:|---:|---|
| ConsumerBenchmarks.ConsumeAll | MessageCount: 100, MessageSize: 100 | 10 | 1.07 | 0.33–1.27 | 88% | ⚠ Low |
| ConsumerBenchmarks.ConsumeAll | MessageCount: 100, MessageSize: 1000 | 10 | 1.22 | 0.42–1.35 | 76% | ⚠ Low |
| ConsumerBenchmarks.ConsumeAll | MessageCount: 1000, MessageSize: 100 | 10 | 0.77 | 0.23–0.98 | 98% | ⚠ Low |
| ConsumerBenchmarks.ConsumeAll | MessageCount: 1000, MessageSize: 1000 | 10 | 1.39 | 0.48–2.31 | 132% | ⚠ Low |
| ConsumerPollBenchmarks.PollSingle | PollsPerIteration: 400000, MessageSize: 100 | 10 | 0.10 | 0.04–0.11 | 77% | ⚠ Low |
| ConsumerPollBenchmarks.PollSingle | PollsPerIteration: 400000, MessageSize: 1000 | 10 | 0.26 | 0.15–0.70 | 209% | ⚠ Low |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 100, BatchSize: 100 | 2 | 1.02 | 0.84–1.20 | 36% | ⚠ Low |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 100, BatchSize: 1000 | 2 | 1.03 | 0.82–1.24 | 40% | ⚠ Low |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 1000, BatchSize: 100 | 2 | 0.86 | 0.76–0.97 | 25% | Stable |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 1000, BatchSize: 1000 | 2 | 0.65 | 0.55–0.74 | 29% | Stable |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 100, BatchSize: 100 | 2 | 0.44 | 0.42–0.46 | 7% | Stable |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 100, BatchSize: 1000 | 2 | 0.49 | 0.48–0.50 | 5% | Stable |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 1000, BatchSize: 100 | 2 | 0.43 | 0.41–0.44 | 6% | Stable |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 1000, BatchSize: 1000 | 2 | 1.19 | 1.05–1.33 | 24% | Stable |
| ProducerSingleBenchmarks.ProduceSingleLinger5 | MessageSize: 100 | 2 | 0.04 | 0.02–0.05 | 81% | ⚠ Low |
| ProducerSingleBenchmarks.ProduceSingleLinger5 | MessageSize: 1000 | 2 | 0.04 | 0.02–0.05 | 75% | ⚠ Low |
| ProducerSingleBenchmarks.ProduceSingleNoLinger | MessageSize: 100 | 2 | 0.81 | 0.74–0.87 | 16% | Stable |
| ProducerSingleBenchmarks.ProduceSingleNoLinger | MessageSize: 1000 | 2 | 0.81 | 0.75–0.87 | 15% | Stable |

</details>

<details>
<summary>Latest run — producer benchmarks</summary>

| Method                               | Categories    | MessageSize | BatchSize | Mean        | Error     | StdDev    | Ratio | RatioSD | Gen0     | Gen1    | Allocated | Alloc Ratio | Confidence |
|------------------------------------- |-------------- |------------ |---------- |------------:|----------:|----------:|------:|--------:|---------:|--------:|----------:|------------:|---|
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **100**         | **100**       |  **6,161.8 μs** |  **65.81 μs** |  **39.16 μs** |  **1.00** |    **0.00** |        **-** |       **-** |  **105065 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 100         | 100       |  2,627.0 μs |  27.57 μs |  16.41 μs |  0.43 |    0.00 |        - |       - |    5146 B |        0.05 | Stable |
|                                      |               |             |           |             |           |           |       |         |          |         |           |             | — |
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **100**         | **1000**      |  **7,570.5 μs** |  **94.18 μs** |  **56.04 μs** |  **1.00** |    **0.00** |  **62.5000** | **31.2500** | **1048355 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 100         | 1000      |  3,638.3 μs |  43.34 μs |  22.67 μs |  0.48 |    0.00 |        - |       - |   49407 B |        0.05 | Stable |
|                                      |               |             |           |             |           |           |       |         |          |         |           |             | — |
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **1000**        | **100**       |  **6,326.8 μs** |  **58.00 μs** |  **38.37 μs** |  **1.00** |    **0.00** |   **7.8125** |       **-** |  **194676 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 1000        | 100       |  2,764.1 μs |  83.41 μs |  55.17 μs |  0.44 |    0.01 |        - |       - |    6217 B |        0.03 | Stable |
|                                      |               |             |           |             |           |           |       |         |          |         |           |             | — |
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **1000**        | **1000**      | **11,651.1 μs** | **343.18 μs** | **226.99 μs** |  **1.00** |    **0.00** | **109.3750** | **46.8750** | **1944700 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 1000        | 1000      | 11,950.9 μs | 559.45 μs | 370.04 μs |  1.03 |    0.04 |        - |       - |   50507 B |        0.03 | Stable |
|                                      |               |             |           |             |           |           |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **100**         | **100**       |    **128.5 μs** |   **1.40 μs** |   **0.83 μs** |  **1.00** |    **0.00** |   **1.7090** |       **-** |   **30400 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 100         | 100       |    111.3 μs |  10.31 μs |   6.82 μs |  0.87 |    0.05 |        - |       - |      12 B |       0.000 | Stable |
|                                      |               |             |           |             |           |           |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **100**         | **1000**      |  **1,284.2 μs** |  **12.25 μs** |   **7.29 μs** |  **1.00** |    **0.00** |  **17.5781** |       **-** |  **304000 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 100         | 1000      |  1,036.1 μs |  78.64 μs |  52.02 μs |  0.81 |    0.04 |        - |       - |     121 B |       0.000 | Stable |
|                                      |               |             |           |             |           |           |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **1000**        | **100**       |  **1,076.9 μs** |  **27.81 μs** |  **18.40 μs** |  **1.00** |    **0.00** |   **7.0801** |       **-** |  **121381 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 1000        | 100       |    802.9 μs |  31.79 μs |  21.03 μs |  0.75 |    0.02 |        - |       - |     105 B |       0.001 | Stable |
|                                      |               |             |           |             |           |           |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **1000**        | **1000**      | **10,686.9 μs** | **166.95 μs** |  **87.32 μs** |  **1.00** |    **0.00** |  **70.3125** |       **-** | **1213239 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 1000        | 1000      |  7,917.0 μs | 402.65 μs | 266.33 μs |  0.74 |    0.02 |        - |       - |     547 B |       0.000 | Stable |

| Method                          | Categories            | MessageSize | Mean       | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|-------------------------------- |---------------------- |------------ |-----------:|---------:|---------:|------:|----------:|------------:|
| **Confluent_ProduceSingleLinger5**  | **SingleProduceLinger5**  | **100**         | **5,473.5 μs** | **22.86 μs** | **15.12 μs** |  **1.00** |    **1096 B** |        **1.00** |
| Dekaf_ProduceSingleLinger5      | SingleProduceLinger5  | 100         |   275.2 μs |  1.37 μs |  0.72 μs |  0.05 |     288 B |        0.26 |
|                                 |                       |             |            |          |          |       |           |             |
| **Confluent_ProduceSingleLinger5**  | **SingleProduceLinger5**  | **1000**        | **5,472.4 μs** | **14.49 μs** |  **8.62 μs** |  **1.00** |    **1992 B** |        **1.00** |
| Dekaf_ProduceSingleLinger5      | SingleProduceLinger5  | 1000        |   278.8 μs |  1.81 μs |  1.20 μs |  0.05 |     288 B |        0.14 |
|                                 |                       |             |            |          |          |       |           |             |
| **Confluent_ProduceSingleNoLinger** | **SingleProduceNoLinger** | **100**         |   **310.0 μs** |  **2.70 μs** |  **1.61 μs** |  **1.00** |    **1081 B** |        **1.00** |
| Dekaf_ProduceSingleNoLinger     | SingleProduceNoLinger | 100         |   271.0 μs |  2.59 μs |  1.71 μs |  0.87 |     288 B |        0.27 |
|                                 |                       |             |            |          |          |       |           |             |
| **Confluent_ProduceSingleNoLinger** | **SingleProduceNoLinger** | **1000**        |   **316.1 μs** |  **4.45 μs** |  **2.33 μs** |  **1.00** |    **1977 B** |        **1.00** |
| Dekaf_ProduceSingleNoLinger     | SingleProduceNoLinger | 1000        |   275.1 μs |  3.23 μs |  2.14 μs |  0.87 |     288 B |        0.15 |

</details>

<details>
<summary>Latest run — consumer benchmarks</summary>

| Method               | MessageCount | MessageSize | Mean      | Error      | StdDev     | Ratio | RatioSD | Allocated  | Alloc Ratio | Confidence |
|--------------------- |------------- |------------ |----------:|-----------:|-----------:|------:|--------:|-----------:|------------:|---|
| **Confluent_ConsumeAll** | **100**          | **100**         | **101.21 μs** |  **25.789 μs** |  **11.451 μs** |  **1.00** |    **0.00** |    **66.2 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 100          | 100         |  32.02 μs |   7.141 μs |   3.171 μs |  0.32 |    0.04 |   26.75 KB |        0.40 | Stable |
|                      |              |             |           |            |            |       |         |            |             | — |
| **Confluent_ConsumeAll** | **100**          | **1000**        | **124.02 μs** |  **20.740 μs** |  **10.847 μs** |  **1.00** |    **0.00** |  **241.98 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 100          | 1000        |  54.85 μs |  14.922 μs |   7.805 μs |  0.45 |    0.07 |  202.53 KB |        0.84 | Stable |
|                      |              |             |           |            |            |       |         |            |             | — |
| **Confluent_ConsumeAll** | **1000**         | **100**         | **749.98 μs** |  **35.562 μs** |  **15.790 μs** |  **1.00** |    **0.00** |   **649.8 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 1000         | 100         | 178.61 μs |  17.797 μs |   7.902 μs |  0.24 |    0.01 |  258.78 KB |        0.40 | Stable |
|                      |              |             |           |            |            |       |         |            |             | — |
| **Confluent_ConsumeAll** | **1000**         | **1000**        | **943.83 μs** |  **15.251 μs** |   **6.772 μs** |  **1.00** |    **0.00** | **2407.61 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 1000         | 1000        | 822.10 μs | 949.815 μs | 496.772 μs |  0.87 |    0.50 | 2016.59 KB |        0.84 | ⚠ Low |

| Method               | PollsPerIteration | MessageSize | Mean       | Error       | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio | Confidence |
|--------------------- |------------------ |------------ |-----------:|------------:|----------:|------:|--------:|-------:|----------:|------------:|---|
| **Confluent_PollSingle** | **400000**            | **100**         | **5,817.4 ns** |   **106.41 ns** |  **70.38 ns** |  **1.00** |    **0.00** | **0.0375** |     **654 B** |        **1.00** | Stable |
| Dekaf_PollSingle     | 400000            | 100         |   340.1 ns |     5.93 ns |   3.53 ns |  0.06 |    0.00 | 0.0150 |     270 B |        0.41 | Stable |
|                      |                   |             |            |             |           |       |         |        |           |             | — |
| **Confluent_PollSingle** | **400000**            | **1000**        | **3,216.1 ns** | **1,499.50 ns** | **991.83 ns** |  **1.00** |    **0.00** | **0.1450** |    **2454 B** |        **1.00** | Stable |
| Dekaf_PollSingle     | 400000            | 1000        |   767.0 ns |    54.06 ns |  35.76 ns |  0.28 |    0.15 | 0.1225 |    2071 B |        0.84 | Stable |

</details>

<details>
<summary>Protocol serialization — Dekaf internals</summary>

Wire protocol serialization/deserialization. **Allocated = `-` means zero heap allocations** — the goal of Dekaf's design.

| Method                     | Mean      | Error    | StdDev   | Gen0   | Allocated |
|--------------------------- |----------:|---------:|---------:|-------:|----------:|
| ReadDescribeGroupsV5       | 334.78 ns | 3.908 ns | 1.015 ns | 0.0730 |    1224 B |
| WriteFindCoordinatorV6     |  17.52 ns | 0.137 ns | 0.021 ns |      - |         - |
| WriteDescribeGroupsV6      |  34.40 ns | 0.317 ns | 0.049 ns |      - |         - |
| WriteListConfigResourcesV1 |  15.48 ns | 0.117 ns | 0.018 ns |      - |         - |

| Method       | Version | Mean     | Error     | StdDev    | Allocated |
|------------- |-------- |---------:|----------:|----------:|----------:|
| **WriteRequest** | **0**       | **1.451 μs** | **0.0600 μs** | **0.0156 μs** |         **-** |
| **WriteRequest** | **1**       | **1.445 μs** | **0.0069 μs** | **0.0011 μs** |         **-** |

| Method       | Version | Mean     | Error     | StdDev    | Allocated |
|------------- |-------- |---------:|----------:|----------:|----------:|
| **WriteRequest** | **8**       | **1.744 μs** | **0.0166 μs** | **0.0026 μs** |         **-** |
| **WriteRequest** | **9**       | **1.723 μs** | **0.0020 μs** | **0.0003 μs** |         **-** |
| **WriteRequest** | **10**      | **1.730 μs** | **0.0152 μs** | **0.0023 μs** |         **-** |
| **WriteRequest** | **11**      | **1.734 μs** | **0.0148 μs** | **0.0038 μs** |         **-** |

| Method                   | Version | Mean     | Error    | StdDev   | Allocated |
|------------------------- |-------- |---------:|---------:|---------:|----------:|
| **WriteOffsetCommitRequest** | **9**       | **71.18 ns** | **1.533 ns** | **0.398 ns** |         **-** |
| WriteOffsetFetchRequest  | 9       | 74.65 ns | 0.235 ns | 0.036 ns |         - |
| **WriteOffsetCommitRequest** | **10**      | **77.13 ns** | **0.912 ns** | **0.237 ns** |         **-** |
| WriteOffsetFetchRequest  | 10      | 70.46 ns | 1.669 ns | 0.433 ns |         - |

| Method                                                       | Mean         | Error       | StdDev      | Gen0    | Gen1    | Allocated |
|------------------------------------------------------------- |-------------:|------------:|------------:|--------:|--------:|----------:|
| &#39;Write 1000 Int32s&#39;                                          |   1,608.7 ns |     3.99 ns |     2.37 ns |       - |       - |         - |
| &#39;Write 100 Strings (100 chars)&#39;                              |   1,425.7 ns |     9.47 ns |     4.95 ns |       - |       - |         - |
| &#39;Write 100 Strings (300 chars)&#39;                              |   1,966.0 ns |     9.91 ns |     5.90 ns |       - |       - |         - |
| &#39;Write 100 String spans (300 chars)&#39;                         |   1,945.6 ns |    18.20 ns |    12.04 ns |       - |       - |         - |
| &#39;Write 100 CompactStrings&#39;                                   |   1,309.8 ns |     4.06 ns |     2.12 ns |       - |       - |         - |
| &#39;Write 100 CompactStrings (300 chars)&#39;                       |   3,535.8 ns |     9.14 ns |     6.04 ns |       - |       - |         - |
| &#39;Write 100 CompactString spans (300 chars)&#39;                  |   3,542.3 ns |     7.61 ns |     4.53 ns |       - |       - |         - |
| &#39;Write 1000 VarInts&#39;                                         |   2,834.4 ns |     4.29 ns |     2.84 ns |       - |       - |         - |
| &#39;Read 1000 Int32s&#39;                                           |     944.7 ns |     2.50 ns |     1.65 ns |       - |       - |         - |
| &#39;Read 1000 VarInts&#39;                                          |   1,820.0 ns |     6.39 ns |     3.80 ns |       - |       - |         - |
| &#39;Write RecordBatch (10 records)&#39;                             |     608.7 ns |     1.41 ns |     0.93 ns |       - |       - |         - |
| &#39;Write RecordBatch pre-serialized (10 records)&#39;              |     567.7 ns |     1.03 ns |     0.62 ns |       - |       - |         - |
| &#39;Read RecordBatch (10 records)&#39;                              |     115.5 ns |     0.44 ns |     0.29 ns |       - |       - |         - |
| &#39;Read Gzip RecordBatch (10 records)&#39;                         |   1,311.2 ns |     4.64 ns |     3.07 ns |  0.0076 |       - |     144 B |
| &#39;Read + Iterate RecordBatch (10 records)&#39;                    |     919.8 ns |     6.39 ns |     3.80 ns |       - |       - |         - |
| &#39;Read + Iterate RecordBatch (1000 records, 1 KB)&#39;            | 126,187.1 ns |   465.51 ns |   307.91 ns |       - |       - |         - |
| &#39;Read + Iterate RecordBatch (1000 records, 1 KB, 2 headers)&#39; | 364,252.1 ns | 5,128.35 ns | 3,392.08 ns | 34.1797 | 23.9258 |  578344 B |
| &#39;Read Records, memory-backed reader (1000 records, 1 KB)&#39;    |  57,718.8 ns |   991.63 ns |   655.90 ns |       - |       - |         - |
| &#39;Read Records, span-backed reader (1000 records, 1 KB)&#39;      | 125,186.9 ns | 2,545.91 ns | 1,331.56 ns | 63.5986 |       - | 1064000 B |

| Method                                        | Mean       | Error    | StdDev  | Ratio | Gen0   | Allocated | Alloc Ratio |
|---------------------------------------------- |-----------:|---------:|--------:|------:|-------:|----------:|------------:|
| ReadDescribeResponseV0                        |   797.6 ns | 16.32 ns | 4.24 ns |  1.00 | 0.0200 |   1.67 KB |        1.00 |
| ReadDescribeResponseV1                        |   817.3 ns |  8.67 ns | 2.25 ns |  1.02 | 0.0200 |   1.71 KB |        1.02 |
| ReadDescribeResponseV1WithTopologyDescription | 1,291.5 ns | 35.92 ns | 9.33 ns |  1.62 | 0.0324 |   2.66 KB |        1.59 |

| Method                             | Mean       | Error     | StdDev    | Gen0   | Allocated |
|----------------------------------- |-----------:|----------:|----------:|-------:|----------:|
| WriteStreamsGroupHeartbeatV0       | 160.839 ns | 0.1058 ns | 0.0164 ns |      - |         - |
| GetCachedSteadyStateHeartbeat      |   3.609 ns | 0.0118 ns | 0.0031 ns |      - |         - |
| ReadSteadyStateHeartbeatResponseV0 |  47.430 ns | 1.0662 ns | 0.1650 ns | 0.0095 |     160 B |
| ReadSteadyStateHeartbeatResponseV1 |  47.546 ns | 0.3754 ns | 0.0975 ns | 0.0095 |     160 B |

| Method                                  | Mean      | Error    | StdDev   | Gen0   | Allocated |
|---------------------------------------- |----------:|---------:|---------:|-------:|----------:|
| WriteTopologyDescriptionUpdateV0        | 328.95 ns | 3.859 ns | 1.002 ns |      - |         - |
| ReadTopologyDescriptionUpdateResponseV0 |  10.98 ns | 0.481 ns | 0.074 ns | 0.0019 |      32 B |

</details>

<details>
<summary>Serializers — Dekaf internals</summary>

| Method                                                         | Job        | InvocationCount | UnrollFactor | Mean         | Error      | StdDev     | Median       | Max          | Ratio | RatioSD | Allocated | Alloc Ratio |
|--------------------------------------------------------------- |----------- |---------------- |------------- |-------------:|-----------:|-----------:|-------------:|-------------:|------:|--------:|----------:|------------:|
| &#39;Prepare stable generic Avro schema&#39;                           | DefaultJob | Default         | 16           |     9.469 ns |  0.0273 ns |  0.0242 ns |     9.469 ns |     9.530 ns |  1.00 |    0.00 |         - |          NA |
| &#39;Prepare equivalent generic Avro schema instance&#39;              | DefaultJob | Default         | 16           |    94.043 ns |  0.5565 ns |  0.5206 ns |    93.775 ns |    95.077 ns |  9.93 |    0.06 |         - |          NA |
| &#39;Prepare generic Avro schema beyond strong cache&#39;              | DefaultJob | Default         | 16           |    14.222 ns |  0.0508 ns |  0.0450 ns |    14.208 ns |    14.323 ns |  1.50 |    0.01 |         - |          NA |
| &#39;Serialize prepared int-only generic Avro record&#39;              | DefaultJob | Default         | 16           |    30.415 ns |  0.0363 ns |  0.0284 ns |    30.419 ns |    30.461 ns |  3.21 |    0.01 |         - |          NA |
| &#39;Serialize prepared int + string generic Avro record&#39;          | DefaultJob | Default         | 16           |    49.645 ns |  0.3078 ns |  0.2728 ns |    49.511 ns |    50.226 ns |  5.24 |    0.03 |         - |          NA |
| &#39;Serialize rule-free record with inline validation enabled&#39;    | DefaultJob | Default         | 16           |    54.113 ns |  0.1639 ns |  0.1368 ns |    54.061 ns |    54.436 ns |  5.71 |    0.02 |         - |          NA |
| &#39;Serialize rule-free record with validation and rule executor&#39; | DefaultJob | Default         | 16           |    92.923 ns |  0.2637 ns |  0.2202 ns |    92.839 ns |    93.464 ns |  9.81 |    0.03 |         - |          NA |
| &#39;Serialize nullable-int array generic Avro record&#39;             | DefaultJob | Default         | 16           |    93.666 ns |  0.3504 ns |  0.3107 ns |    93.584 ns |    94.350 ns |  9.89 |    0.04 |         - |          NA |
| &#39;Serialize nullable-int Collection&lt;T&gt; generic Avro record&#39;     | DefaultJob | Default         | 16           |   107.429 ns |  0.5717 ns |  0.5068 ns |   107.213 ns |   108.603 ns | 11.34 |    0.06 |         - |          NA |
| &#39;Serialize scalar-union generic Avro record&#39;                   | DefaultJob | Default         | 16           |    55.633 ns |  0.2753 ns |  0.2441 ns |    55.590 ns |    56.215 ns |  5.88 |    0.03 |         - |          NA |
| &#39;Serialize nullable-string non-generic collection&#39;             | DefaultJob | Default         | 16           |   125.059 ns |  0.6094 ns |  0.5089 ns |   124.849 ns |   126.383 ns | 13.21 |    0.06 |         - |          NA |
| &#39;Serialize dictionary-map generic Avro record&#39;                 | DefaultJob | Default         | 16           |   108.864 ns |  0.7397 ns |  0.6558 ns |   108.619 ns |   109.954 ns | 11.50 |    0.07 |         - |          NA |
| &#39;Serialize conditional-logical union fallback&#39;                 | DefaultJob | Default         | 16           |    66.498 ns |  0.1122 ns |  0.0876 ns |    66.472 ns |    66.700 ns |  7.02 |    0.02 |         - |          NA |
| &#39;Serialize value-logical union string list&#39;                    | DefaultJob | Default         | 16           |   131.565 ns |  1.4719 ns |  1.3048 ns |   131.019 ns |   134.574 ns | 13.89 |    0.14 |         - |          NA |
| &#39;Serialize non-generic nested-record collection&#39;               | DefaultJob | Default         | 16           |    62.295 ns |  0.5706 ns |  0.5058 ns |    62.047 ns |    63.529 ns |  6.58 |    0.05 |         - |          NA |
| &#39;Serialize generic nested-record list&#39;                         | DefaultJob | Default         | 16           |    63.074 ns |  0.1023 ns |  0.0957 ns |    63.055 ns |    63.262 ns |  6.66 |    0.02 |         - |          NA |
| &#39;Serialize prepared SpecificRecord (int + string)&#39;             | DefaultJob | Default         | 16           |    43.064 ns |  0.1614 ns |  0.1430 ns |    43.009 ns |    43.387 ns |  4.55 |    0.02 |         - |          NA |
| &#39;Serialize alternating small/large generic Avro records&#39;       | DefaultJob | Default         | 16           |   248.531 ns |  0.7560 ns |  0.7072 ns |   248.418 ns |   249.841 ns | 26.25 |    0.10 |         - |          NA |
|                                                                |            |                 |              |              |            |            |              |              |       |         |           |             |
| &#39;Prepare newly parsed equivalent schema beyond strong cache&#39;   | Job-CNUJVU | 1               | 1            |   177.226 ns |  3.1303 ns |  6.1789 ns |   174.671 ns |   194.290 ns |     ? |       ? |      40 B |           ? |
| &#39;Prepare three rotating logical schemas beyond strong cache&#39;   | Job-CNUJVU | 1               | 1            |   306.706 ns |  6.1078 ns |  8.7596 ns |   301.933 ns |   328.427 ns |     ? |       ? |      41 B |           ? |
| &#39;Prepare first-seen generic Avro schema beyond strong cache&#39;   | Job-CNUJVU | 1               | 1            | 2,935.191 ns | 57.6978 ns | 80.8842 ns | 2,897.561 ns | 3,142.528 ns |     ? |       ? |    5042 B |           ? |
| &#39;Serialize alternating exact generic schemas&#39;                  | Job-CNUJVU | 1               | 1            |    30.532 ns |  0.5208 ns |  0.4871 ns |    30.573 ns |    31.199 ns |     ? |       ? |         - |           ? |

| Method                                 | Mean         | Error         | StdDev     | Allocated |
|--------------------------------------- |-------------:|--------------:|-----------:|----------:|
| SerializeCached                        |    22.624 ns |     6.1526 ns |  0.3372 ns |         - |
| SerializeCachedHeader                  |    39.178 ns |     2.9870 ns |  0.1637 ns |         - |
| SerializeCachedLatestVersion           |    22.419 ns |     5.9996 ns |  0.3289 ns |         - |
| SerializeCachedWithInlineValidation    | 9,727.051 ns | 1,269.8105 ns | 69.6026 ns |         - |
| SerializeCachedWithoutInlineValidation | 2,537.622 ns |   273.2869 ns | 14.9798 ns |         - |
| PrepareCached                          |     4.807 ns |     0.6629 ns |  0.0363 ns |         - |

| Method                                 | Categories | Mean           | Error         | StdDev        | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|--------------------------------------- |----------- |---------------:|--------------:|--------------:|------:|--------:|-------:|----------:|------------:|
| &#39;Serialize 100 Messages (key+value)&#39;   | Batch      |   4,721.151 ns |    40.0858 ns |    23.8544 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;Serialize JSON (custom encoder)&#39;      | Json       |      63.784 ns |     1.8944 ns |     1.2530 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (alternating options)&#39; | Json       |      76.076 ns |     2.3170 ns |     1.5325 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (2 MiB object)&#39;        | Json       | 139,137.333 ns | 2,003.7389 ns | 1,192.3929 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (2 MiB then small)&#39;    | Json       |  68,154.427 ns | 2,305.7643 ns | 1,372.1233 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;Serialize String (10 chars)&#39;          | Scalar     |       6.036 ns |     0.0470 ns |     0.0311 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize String (100 chars)&#39;         | Scalar     |       7.109 ns |     0.2424 ns |     0.1603 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize String (1000 chars)&#39;        | Scalar     |      16.220 ns |     0.4183 ns |     0.2767 ns |     ? |       ? |      - |         - |           ? |
| &#39;Deserialize String&#39;                   | Scalar     |      17.789 ns |     0.4928 ns |     0.2932 ns |     ? |       ? | 0.0134 |     224 B |           ? |
| &#39;Deserialize JSON String&#39;              | Scalar     |      45.869 ns |     0.9937 ns |     0.5913 ns |     ? |       ? | 0.0134 |     224 B |           ? |
| &#39;Serialize Int32&#39;                      | Scalar     |       1.841 ns |     0.0159 ns |     0.0083 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (small object)&#39;        | Scalar     |      59.433 ns |     0.1372 ns |     0.0817 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;ReusableBufferWriter Unicode&#39;         | Unicode    |      89.376 ns |     0.2837 ns |     0.1484 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;ArrayBufferWriter + Copy&#39;             | Writer     |      35.360 ns |     0.9722 ns |     0.6430 ns |  1.00 |    0.00 | 0.0186 |     312 B |        1.00 |
| &#39;ReusableBufferWriter Direct&#39;          | Writer     |      25.565 ns |     0.8725 ns |     0.5771 ns |  0.72 |    0.02 |      - |         - |        0.00 |

</details>

<details>
<summary>Compression — Dekaf internals</summary>

| Method                        | Mean           | Error         | StdDev        | Gen0   | Allocated |
|------------------------------ |---------------:|--------------:|--------------:|-------:|----------:|
| &#39;Snappy Compress 1KB&#39;         |       292.5 ns |       5.43 ns |       3.59 ns | 0.0029 |      48 B |
| &#39;Snappy Compress 1MB&#39;         |    97,830.8 ns |     682.54 ns |     406.17 ns |      - |      48 B |
| &#39;Snappy Decompress 1KB&#39;       |       197.0 ns |       3.21 ns |       2.12 ns | 0.0062 |     104 B |
| &#39;Snappy Decompress 1MB&#39;       |   118,660.1 ns |     138.24 ns |      82.27 ns |      - |     104 B |
| Zstd_PreCompress_1MB          | 1,848,124.7 ns |  17,693.03 ns |  10,528.84 ns |      - |         - |
| Zstd_PreCompress_5MB          | 8,440,701.6 ns | 226,835.23 ns | 134,986.01 ns |      - |         - |
| Lz4_PreCompress_1MB           |   265,866.0 ns |     680.99 ns |     356.17 ns |      - |         - |
| Lz4_PreCompress_5MB           | 1,456,726.1 ns |  16,738.43 ns |  11,071.43 ns |      - |         - |
| Snappy_PreCompress_1MB        |   154,930.3 ns |   2,200.63 ns |   1,309.56 ns |      - |      48 B |
| Snappy_PreCompress_5MB        |   774,760.3 ns |   2,543.12 ns |   1,513.37 ns |      - |     240 B |
| Gzip_PreCompress_1MB          | 2,144,427.0 ns |  16,728.38 ns |   9,954.79 ns |      - |     144 B |
| Brotli_PreCompress_1MB        | 1,041,902.0 ns |  14,130.95 ns |   8,409.10 ns |      - |      32 B |
| Zstd_FetchedBatchRead         |    14,752.3 ns |      86.40 ns |      51.41 ns | 0.0153 |     272 B |
| Zstd_FetchedStreamedBatchRead |    35,030.8 ns |      49.72 ns |      26.00 ns |      - |     272 B |
| Gzip_FetchedBatchRead         |    53,846.0 ns |     640.99 ns |     423.98 ns |      - |     416 B |
| Brotli_FetchedBatchRead       |    58,653.2 ns |     323.93 ns |     192.77 ns |      - |     304 B |
| Lz4_FetchedBatchRead          |    28,321.2 ns |     315.27 ns |     208.53 ns |      - |     272 B |
| Snappy_FetchedBatchRead       |    18,630.2 ns |     119.78 ns |      79.23 ns |      - |     376 B |

</details>

<details>
<summary>How to read these tables</summary>

- **Mean**: Average execution time
- **Error**: Half of 99.9% confidence interval
- **StdDev**: Standard deviation of all measurements
- **Ratio**: Performance relative to that table's baseline row
  - Producer/Consumer tables: baseline is Confluent.Kafka, so `< 1.0` = Dekaf is faster, `> 1.0` = Confluent is faster
  - Dekaf-internals tables (Protocol/Serializer/Compression): baseline is an internal reference implementation, not Confluent
- **RatioSD**: BenchmarkDotNet's uncertainty for the latest run's ratio
- **Confidence**: `⚠ Low` when latest `RatioSD > 0.30` or rolling run spread exceeds 30%
- **Allocated**: Heap memory allocated per operation
  - `-` = Zero allocations (ideal!)

</details>

*Benchmarks run on demand from main through the Benchmarks workflow.*