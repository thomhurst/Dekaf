---
sidebar_position: 13
---

import ComparisonChart, {ComparisonChartGrid} from '@site/src/components/ComparisonChart';

# Benchmark Results

How Dekaf compares to Confluent.Kafka, measured with BenchmarkDotNet on GitHub Actions and refreshed on demand from main.

**Last Updated:** 2026-12-11 17:30 UTC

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
  items={[{"label": "Produce — serial awaited (linger=0)", "note": "1000 B", "dekaf": 120.9, "confluent": 161.6, "dekafDisplay": "120.90 μs (1.3× faster)", "confluentDisplay": "161.60 μs"}, {"label": "Produce — serial awaited (linger=5 ms)", "note": "1000 B", "dekaf": 122.2, "confluent": 5304.4, "dekafDisplay": "122.20 μs (43× faster)", "confluentDisplay": "5.30 ms"}, {"label": "Produce — batches (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 9678.09, "confluent": 7609.06, "dekafDisplay": "9.68 ms (1.3× slower)", "confluentDisplay": "7.61 ms"}, {"label": "Produce — fire-and-forget (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 3373.86, "confluent": 6196.45, "dekafDisplay": "3.37 ms (1.8× faster)", "confluentDisplay": "6.20 ms"}, {"label": "Consume — drain a topic", "note": "1000 B · 1000 messages", "dekaf": 253.8, "confluent": 522.78, "dekafDisplay": "253.80 μs (2.1× faster)", "confluentDisplay": "522.78 μs"}, {"label": "Consume — poll a single message", "note": "1000 B", "dekaf": 0.4875, "confluent": 2.735, "dekafDisplay": "487.5 ns (5.6× faster)", "confluentDisplay": "2.73 μs"}]}
/>

<ComparisonChart
  title="Managed allocations"
  metric="Latest run · bytes per operation"
  description="Managed heap bytes allocated per operation; shorter bars are better."
  better="lower"
  items={[{"label": "Produce — serial awaited (linger=0)", "note": "1000 B", "dekaf": 288.0, "confluent": 1976.0, "dekafDisplay": "288 B (6.9× less)", "confluentDisplay": "1.93 KB"}, {"label": "Produce — serial awaited (linger=5 ms)", "note": "1000 B", "dekaf": 285.0, "confluent": 1992.0, "dekafDisplay": "285 B (7.0× less)", "confluentDisplay": "1.95 KB"}, {"label": "Produce — batches (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 50332.0, "confluent": 1944424.0, "dekafDisplay": "49.15 KB (39× less)", "confluentDisplay": "1.85 MB"}, {"label": "Produce — fire-and-forget (acks=all, idempotent)", "note": "1000 B · batch 1000", "dekaf": 2598.0, "confluent": 1205998.0, "dekafDisplay": "2.54 KB (464× less)", "confluentDisplay": "1.15 MB"}, {"label": "Consume — drain a topic", "note": "1000 B · 1000 messages", "dekaf": 2064814.08, "confluent": 2465392.64, "dekafDisplay": "1.97 MB (1.2× less)", "confluentDisplay": "2.35 MB"}, {"label": "Consume — poll a single message", "note": "1000 B", "dekaf": 2071.0, "confluent": 2454.0, "dekafDisplay": "2.02 KB (1.2× less)", "confluentDisplay": "2.40 KB"}]}
/>

</ComparisonChartGrid>

| Scenario | Speed vs Confluent | Memory vs Confluent | Confidence |
|---|---|---|---|
| Produce — serial awaited (linger=0) | 1.3× faster | 4.8× less | ⚠ Noisy |
| Produce — serial awaited (linger=5 ms) | 43×–47× faster | 5.1× less | ⚠ Noisy |
| Produce — batches (acks=all, idempotent) | 1.3× slower to 2.4× faster | 25× less | ⚠ Noisy |
| Produce — fire-and-forget (acks=all, idempotent) | 1.2× slower to 1.8× faster | 1000× less | ⚠ Noisy |
| Consume — drain a topic | 1.5× slower to 1.3× faster | 1.6× less | ⚠ Noisy |
| Consume — poll a single message | 3.8×–9.9× faster | 1.6× less | ⚠ Noisy |

"On par" means within ±20% — differences that small are runner noise. A range means the result depends on message or batch size; the per-parameter tables below have the detail.

## Full results

<details>
<summary>Cross-run comparison — last 10 runs, per parameter set</summary>

Each ratio pairs Dekaf and Confluent means from the same runner, then reports the median across recent comparable runs. Lower is better; `< 1.0` means Dekaf is faster.

Rows with run spread above 30% are marked low-confidence. Run spread is `(maximum ratio - minimum ratio) / median ratio`.

| Benchmark | Parameters | Runs | Median Ratio | Ratio Range | Run Spread | Confidence |
|---|---|---:|---:|---:|---:|---|
| ConsumerBenchmarks.ConsumeAll | MessageCount: 100, MessageSize: 100 | 10 | 1.12 | 0.43–1.27 | 75% | ⚠ Low |
| ConsumerBenchmarks.ConsumeAll | MessageCount: 100, MessageSize: 1000 | 10 | 1.24 | 0.63–1.35 | 58% | ⚠ Low |
| ConsumerBenchmarks.ConsumeAll | MessageCount: 1000, MessageSize: 100 | 10 | 0.77 | 0.35–0.98 | 83% | ⚠ Low |
| ConsumerBenchmarks.ConsumeAll | MessageCount: 1000, MessageSize: 1000 | 10 | 1.49 | 0.48–2.31 | 123% | ⚠ Low |
| ConsumerPollBenchmarks.PollSingle | PollsPerIteration: 400000, MessageSize: 100 | 10 | 0.10 | 0.04–0.11 | 76% | ⚠ Low |
| ConsumerPollBenchmarks.PollSingle | PollsPerIteration: 400000, MessageSize: 1000 | 10 | 0.27 | 0.15–0.70 | 207% | ⚠ Low |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 100, BatchSize: 100 | 1 | 1.20 | 1.20–1.20 | 0% | ⚠ Insufficient history |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 100, BatchSize: 1000 | 1 | 1.24 | 1.24–1.24 | 0% | ⚠ Insufficient history |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 1000, BatchSize: 100 | 1 | 0.97 | 0.97–0.97 | 0% | ⚠ Insufficient history |
| ProducerBenchmarks.FireAndForgetAllIdempotent | MessageSize: 1000, BatchSize: 1000 | 1 | 0.55 | 0.55–0.55 | 0% | ⚠ Insufficient history |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 100, BatchSize: 100 | 1 | 0.46 | 0.46–0.46 | 0% | ⚠ Insufficient history |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 100, BatchSize: 1000 | 1 | 0.50 | 0.50–0.50 | 0% | ⚠ Insufficient history |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 1000, BatchSize: 100 | 1 | 0.41 | 0.41–0.41 | 0% | ⚠ Insufficient history |
| ProducerBenchmarks.ProduceBatchAllIdempotent | MessageSize: 1000, BatchSize: 1000 | 1 | 1.33 | 1.33–1.33 | 0% | ⚠ Insufficient history |
| ProducerSingleBenchmarks.ProduceSingleLinger5 | MessageSize: 100 | 1 | 0.02 | 0.02–0.02 | 0% | ⚠ Insufficient history |
| ProducerSingleBenchmarks.ProduceSingleLinger5 | MessageSize: 1000 | 1 | 0.02 | 0.02–0.02 | 0% | ⚠ Insufficient history |
| ProducerSingleBenchmarks.ProduceSingleNoLinger | MessageSize: 100 | 1 | 0.74 | 0.74–0.74 | 0% | ⚠ Insufficient history |
| ProducerSingleBenchmarks.ProduceSingleNoLinger | MessageSize: 1000 | 1 | 0.75 | 0.75–0.75 | 0% | ⚠ Insufficient history |

</details>

<details>
<summary>Latest run — producer benchmarks</summary>

| Method                               | Categories    | MessageSize | BatchSize | Mean        | Error        | StdDev     | Ratio | RatioSD | Gen0     | Gen1    | Allocated | Alloc Ratio | Confidence |
|------------------------------------- |-------------- |------------ |---------- |------------:|-------------:|-----------:|------:|--------:|---------:|--------:|----------:|------------:|---|
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **100**         | **100**       | **5,594.91 μs** |    **82.320 μs** |  **48.988 μs** |  **1.00** |    **0.00** |        **-** |       **-** |  **105064 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 100         | 100       | 2,553.02 μs |    39.827 μs |  20.830 μs |  0.46 |    0.01 |        - |       - |    5146 B |        0.05 | Stable |
|                                      |               |             |           |             |              |            |       |         |          |         |           |             | — |
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **100**         | **1000**      | **6,511.73 μs** |    **31.859 μs** |  **16.663 μs** |  **1.00** |    **0.00** |  **62.5000** | **31.2500** | **1048355 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 100         | 1000      | 3,296.99 μs |    80.488 μs |  47.897 μs |  0.51 |    0.01 |        - |       - |   49377 B |        0.05 | Stable |
|                                      |               |             |           |             |              |            |       |         |          |         |           |             | — |
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **1000**        | **100**       | **5,925.96 μs** |    **34.245 μs** |  **22.651 μs** |  **1.00** |    **0.00** |   **7.8125** |       **-** |  **194675 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 1000        | 100       | 2,441.98 μs |    54.204 μs |  32.256 μs |  0.41 |    0.01 |        - |       - |    6018 B |        0.03 | Stable |
|                                      |               |             |           |             |              |            |       |         |          |         |           |             | — |
| **Confluent_ProduceBatchAllIdempotent**  | **BatchProduce**  | **1000**        | **1000**      | **7,609.06 μs** | **1,407.678 μs** | **837.687 μs** |  **1.00** |    **0.00** | **109.3750** | **46.8750** | **1944424 B** |        **1.00** | Stable |
| Dekaf_ProduceBatchAllIdempotent      | BatchProduce  | 1000        | 1000      | 9,678.09 μs |   435.614 μs | 227.834 μs |  1.28 |    0.12 |        - |       - |   50332 B |        0.03 | Stable |
|                                      |               |             |           |             |              |            |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **100**         | **100**       |    **67.32 μs** |     **4.080 μs** |   **2.699 μs** |  **1.00** |    **0.00** |   **1.7090** |       **-** |   **30400 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 100         | 100       |    81.12 μs |     4.061 μs |   2.417 μs |  1.21 |    0.06 |        - |       - |      11 B |       0.000 | Stable |
|                                      |               |             |           |             |              |            |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **100**         | **1000**      |   **656.72 μs** |    **27.833 μs** |  **14.557 μs** |  **1.00** |    **0.00** |  **17.5781** |       **-** |  **304000 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 100         | 1000      |   850.01 μs |   144.083 μs |  85.742 μs |  1.29 |    0.13 |        - |       - |     119 B |       0.000 | Stable |
|                                      |               |             |           |             |              |            |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **1000**        | **100**       |   **527.41 μs** |    **38.835 μs** |  **20.312 μs** |  **1.00** |    **0.00** |   **7.0801** |       **-** |  **121056 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 1000        | 100       |   535.30 μs |   164.230 μs | 108.628 μs |  1.02 |    0.20 |        - |       - |     316 B |       0.003 | Stable |
|                                      |               |             |           |             |              |            |       |         |          |         |           |             | — |
| **Confluent_FireAndForgetAllIdempotent** | **FireAndForget** | **1000**        | **1000**      | **6,196.45 μs** | **1,338.620 μs** | **885.414 μs** |  **1.00** |    **0.00** |  **70.3125** |       **-** | **1205998 B** |       **1.000** | Stable |
| Dekaf_FireAndForgetAllIdempotent     | FireAndForget | 1000        | 1000      | 3,373.86 μs |   774.755 μs | 405.212 μs |  0.55 |    0.10 |        - |       - |    2598 B |       0.002 | Stable |

| Method                          | Categories            | MessageSize | Mean       | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio | Confidence |
|-------------------------------- |---------------------- |------------ |-----------:|----------:|----------:|------:|--------:|----------:|------------:|---|
| **Confluent_ProduceSingleLinger5**  | **SingleProduceLinger5**  | **100**         | **5,539.3 μs** | **402.77 μs** | **239.68 μs** |  **1.00** |    **0.00** |    **1096 B** |        **1.00** | Stable |
| Dekaf_ProduceSingleLinger5      | SingleProduceLinger5  | 100         |   119.4 μs |   2.93 μs |   1.94 μs |  0.02 |    0.00 |     277 B |        0.25 | Stable |
|                                 |                       |             |            |           |           |       |         |           |             | — |
| **Confluent_ProduceSingleLinger5**  | **SingleProduceLinger5**  | **1000**        | **5,304.4 μs** |  **27.16 μs** |  **17.96 μs** |  **1.00** |    **0.00** |    **1992 B** |        **1.00** | Stable |
| Dekaf_ProduceSingleLinger5      | SingleProduceLinger5  | 1000        |   122.2 μs |   1.55 μs |   1.03 μs |  0.02 |    0.00 |     285 B |        0.14 | Stable |
|                                 |                       |             |            |           |           |       |         |           |             | — |
| **Confluent_ProduceSingleNoLinger** | **SingleProduceNoLinger** | **100**         |   **158.6 μs** |   **7.37 μs** |   **4.88 μs** |  **1.00** |    **0.00** |    **1080 B** |        **1.00** | Stable |
| Dekaf_ProduceSingleNoLinger     | SingleProduceNoLinger | 100         |   116.7 μs |   1.88 μs |   1.25 μs |  0.74 |    0.02 |     288 B |        0.27 | Stable |
|                                 |                       |             |            |           |           |       |         |           |             | — |
| **Confluent_ProduceSingleNoLinger** | **SingleProduceNoLinger** | **1000**        |   **161.6 μs** |   **6.95 μs** |   **4.59 μs** |  **1.00** |    **0.00** |    **1976 B** |        **1.00** | Stable |
| Dekaf_ProduceSingleNoLinger     | SingleProduceNoLinger | 1000        |   120.9 μs |   2.93 μs |   1.94 μs |  0.75 |    0.02 |     288 B |        0.15 | Stable |

</details>

<details>
<summary>Latest run — consumer benchmarks</summary>

| Method               | MessageCount | MessageSize | Mean      | Error     | StdDev    | Ratio | RatioSD | Allocated  | Alloc Ratio | Confidence |
|--------------------- |------------- |------------ |----------:|----------:|----------:|------:|--------:|-----------:|------------:|---|
| **Confluent_ConsumeAll** | **100**          | **100**         |  **55.19 μs** | **10.101 μs** |  **4.485 μs** |  **1.00** |    **0.00** |    **66.2 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 100          | 100         |  23.60 μs |  2.717 μs |  1.206 μs |  0.43 |    0.04 |   26.58 KB |        0.40 | Stable |
|                      |              |             |           |           |           |       |         |            |             | — |
| **Confluent_ConsumeAll** | **100**          | **1000**        |  **62.47 μs** |  **3.471 μs** |  **1.541 μs** |  **1.00** |    **0.00** |  **241.98 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 100          | 1000        |  39.15 μs |  2.280 μs |  1.013 μs |  0.63 |    0.02 |  202.36 KB |        0.84 | Stable |
|                      |              |             |           |           |           |       |         |            |             | — |
| **Confluent_ConsumeAll** | **1000**         | **100**         | **430.01 μs** | **17.633 μs** |  **7.829 μs** |  **1.00** |    **0.00** |   **649.8 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 1000         | 100         | 150.35 μs |  4.322 μs |  1.919 μs |  0.35 |    0.01 |  258.61 KB |        0.40 | Stable |
|                      |              |             |           |           |           |       |         |            |             | — |
| **Confluent_ConsumeAll** | **1000**         | **1000**        | **522.78 μs** | **23.317 μs** | **12.195 μs** |  **1.00** |    **0.00** | **2407.61 KB** |        **1.00** | Stable |
| Dekaf_ConsumeAll     | 1000         | 1000        | 253.80 μs | 12.088 μs |  5.367 μs |  0.49 |    0.01 | 2016.42 KB |        0.84 | Stable |

| Method               | PollsPerIteration | MessageSize | Mean       | Error       | StdDev      | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio | Confidence |
|--------------------- |------------------ |------------ |-----------:|------------:|------------:|------:|--------:|-------:|-------:|----------:|------------:|---|
| **Confluent_PollSingle** | **400000**            | **100**         | **5,466.5 ns** |    **76.87 ns** |    **50.84 ns** |  **1.00** |    **0.00** | **0.0375** |      **-** |     **654 B** |        **1.00** | Stable |
| Dekaf_PollSingle     | 400000            | 100         |   200.7 ns |     9.47 ns |     5.63 ns |  0.04 |    0.00 | 0.0150 |      - |     270 B |        0.41 | Stable |
|                      |                   |             |            |             |             |       |         |        |        |           |             | — |
| **Confluent_PollSingle** | **400000**            | **1000**        | **2,735.0 ns** | **1,776.92 ns** | **1,057.42 ns** |  **1.00** |    **0.00** | **0.1450** |      **-** |    **2454 B** |        **1.00** | Stable |
| Dekaf_PollSingle     | 400000            | 1000        |   487.5 ns |    36.25 ns |    21.57 ns |  0.24 |    0.17 | 0.1225 | 0.0025 |    2071 B |        0.84 | Stable |

</details>

<details>
<summary>Protocol serialization — Dekaf internals</summary>

Wire protocol serialization/deserialization. **Allocated = `-` means zero heap allocations** — the goal of Dekaf's design.

| Method                     | Mean      | Error     | StdDev   | Gen0   | Allocated |
|--------------------------- |----------:|----------:|---------:|-------:|----------:|
| ReadDescribeGroupsV5       | 350.79 ns | 23.343 ns | 3.612 ns | 0.0730 |    1224 B |
| WriteFindCoordinatorV6     |  17.82 ns |  0.698 ns | 0.181 ns |      - |         - |
| WriteDescribeGroupsV6      |  34.07 ns |  0.309 ns | 0.080 ns |      - |         - |
| WriteListConfigResourcesV1 |  15.49 ns |  0.115 ns | 0.018 ns |      - |         - |

| Method       | Version | Mean     | Error    | StdDev  | Allocated |
|------------- |-------- |---------:|---------:|--------:|----------:|
| **WriteRequest** | **0**       | **998.2 ns** | **11.35 ns** | **1.76 ns** |         **-** |
| **WriteRequest** | **1**       | **997.7 ns** | **10.91 ns** | **1.69 ns** |         **-** |

| Method       | Version | Mean     | Error     | StdDev    | Allocated |
|------------- |-------- |---------:|----------:|----------:|----------:|
| **WriteRequest** | **8**       | **2.408 μs** | **0.0100 μs** | **0.0015 μs** |         **-** |
| **WriteRequest** | **9**       | **2.428 μs** | **0.0179 μs** | **0.0028 μs** |         **-** |
| **WriteRequest** | **10**      | **2.454 μs** | **0.0248 μs** | **0.0064 μs** |         **-** |
| **WriteRequest** | **11**      | **2.437 μs** | **0.0909 μs** | **0.0236 μs** |         **-** |

| Method                   | Version | Mean     | Error    | StdDev   | Allocated |
|------------------------- |-------- |---------:|---------:|---------:|----------:|
| **WriteOffsetCommitRequest** | **9**       | **88.57 ns** | **1.321 ns** | **0.204 ns** |         **-** |
| WriteOffsetFetchRequest  | 9       | 82.19 ns | 1.287 ns | 0.199 ns |         - |
| **WriteOffsetCommitRequest** | **10**      | **87.11 ns** | **2.266 ns** | **0.589 ns** |         **-** |
| WriteOffsetFetchRequest  | 10      | 80.04 ns | 1.123 ns | 0.174 ns |         - |

| Method                                                       | Mean          | Error        | StdDev       | Gen0    | Gen1   | Allocated |
|------------------------------------------------------------- |--------------:|-------------:|-------------:|--------:|-------:|----------:|
| &#39;Write 1000 Int32s&#39;                                          |   1,162.63 ns |     2.286 ns |     1.512 ns |       - |      - |         - |
| &#39;Write 100 Strings (100 chars)&#39;                              |     948.76 ns |     3.565 ns |     2.122 ns |       - |      - |         - |
| &#39;Write 100 Strings (300 chars)&#39;                              |   1,387.10 ns |    10.051 ns |     6.648 ns |       - |      - |         - |
| &#39;Write 100 String spans (300 chars)&#39;                         |   1,362.28 ns |     9.577 ns |     6.335 ns |       - |      - |         - |
| &#39;Write 100 CompactStrings&#39;                                   |     960.04 ns |     8.889 ns |     5.880 ns |       - |      - |         - |
| &#39;Write 100 CompactStrings (300 chars)&#39;                       |   2,227.69 ns |    20.455 ns |    13.530 ns |       - |      - |         - |
| &#39;Write 100 CompactString spans (300 chars)&#39;                  |   2,226.30 ns |    13.909 ns |     9.200 ns |       - |      - |         - |
| &#39;Write 1000 VarInts&#39;                                         |   1,875.28 ns |     7.589 ns |     5.019 ns |       - |      - |         - |
| &#39;Read 1000 Int32s&#39;                                           |     579.24 ns |     1.984 ns |     1.181 ns |       - |      - |         - |
| &#39;Read 1000 VarInts&#39;                                          |   1,382.84 ns |     3.358 ns |     1.998 ns |       - |      - |         - |
| &#39;Write RecordBatch (10 records)&#39;                             |     313.57 ns |     1.752 ns |     1.043 ns |       - |      - |         - |
| &#39;Write RecordBatch pre-serialized (10 records)&#39;              |     323.08 ns |     1.170 ns |     0.696 ns |       - |      - |         - |
| &#39;Read RecordBatch (10 records)&#39;                              |      92.90 ns |     0.221 ns |     0.146 ns |       - |      - |         - |
| &#39;Read Gzip RecordBatch (10 records)&#39;                         |     862.57 ns |     6.349 ns |     3.778 ns |  0.0010 |      - |     144 B |
| &#39;Read + Iterate RecordBatch (10 records)&#39;                    |     494.32 ns |     0.465 ns |     0.243 ns |       - |      - |         - |
| &#39;Read + Iterate RecordBatch (1000 records, 1 KB)&#39;            |  78,065.91 ns |   153.179 ns |   101.319 ns |       - |      - |         - |
| &#39;Read + Iterate RecordBatch (1000 records, 1 KB, 2 headers)&#39; | 338,965.83 ns | 6,300.415 ns | 4,167.335 ns |  6.8359 | 3.4180 |  578344 B |
| &#39;Read Records, memory-backed reader (1000 records, 1 KB)&#39;    |  22,306.32 ns |    52.490 ns |    34.719 ns |       - |      - |         - |
| &#39;Read Records, span-backed reader (1000 records, 1 KB)&#39;      | 128,835.14 ns | 6,836.405 ns | 4,068.235 ns | 12.6953 |      - | 1064000 B |

| Method                                        | Mean       | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------------------------------------- |-----------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| ReadDescribeResponseV0                        |   963.9 ns | 50.17 ns | 13.03 ns |  1.00 |    0.00 | 0.1020 |   1.67 KB |        1.00 |
| ReadDescribeResponseV1                        |   943.4 ns | 23.69 ns |  3.67 ns |  0.98 |    0.01 | 0.1040 |   1.71 KB |        1.02 |
| ReadDescribeResponseV1WithTopologyDescription | 1,411.1 ns | 19.52 ns |  5.07 ns |  1.46 |    0.02 | 0.1621 |   2.66 KB |        1.59 |

| Method                             | Mean       | Error     | StdDev    | Gen0   | Allocated |
|----------------------------------- |-----------:|----------:|----------:|-------:|----------:|
| WriteStreamsGroupHeartbeatV0       | 161.182 ns | 2.2276 ns | 0.3447 ns |      - |         - |
| GetCachedSteadyStateHeartbeat      |   3.607 ns | 0.0436 ns | 0.0067 ns |      - |         - |
| ReadSteadyStateHeartbeatResponseV0 |  48.966 ns | 2.2650 ns | 0.3505 ns | 0.0095 |     160 B |
| ReadSteadyStateHeartbeatResponseV1 |  50.322 ns | 0.8228 ns | 0.2137 ns | 0.0095 |     160 B |

| Method                                  | Mean       | Error     | StdDev    | Gen0   | Allocated |
|---------------------------------------- |-----------:|----------:|----------:|-------:|----------:|
| WriteTopologyDescriptionUpdateV0        | 233.969 ns | 2.9196 ns | 0.4518 ns |      - |         - |
| ReadTopologyDescriptionUpdateResponseV0 |   6.724 ns | 0.5194 ns | 0.0804 ns | 0.0019 |      32 B |

</details>

<details>
<summary>Serializers — Dekaf internals</summary>

| Method                                                         | Job        | InvocationCount | UnrollFactor | Mean         | Error      | StdDev     | Median       | Max          | Ratio | RatioSD | Allocated | Alloc Ratio |
|--------------------------------------------------------------- |----------- |---------------- |------------- |-------------:|-----------:|-----------:|-------------:|-------------:|------:|--------:|----------:|------------:|
| &#39;Prepare stable generic Avro schema&#39;                           | DefaultJob | Default         | 16           |     6.400 ns |  0.0279 ns |  0.0247 ns |     6.402 ns |     6.441 ns |  1.00 |    0.00 |         - |          NA |
| &#39;Prepare equivalent generic Avro schema instance&#39;              | DefaultJob | Default         | 16           |    96.862 ns |  0.6145 ns |  0.5131 ns |    96.657 ns |    97.870 ns | 15.13 |    0.10 |         - |          NA |
| &#39;Prepare generic Avro schema beyond strong cache&#39;              | DefaultJob | Default         | 16           |    17.231 ns |  0.0516 ns |  0.0458 ns |    17.241 ns |    17.313 ns |  2.69 |    0.01 |         - |          NA |
| &#39;Serialize prepared int-only generic Avro record&#39;              | DefaultJob | Default         | 16           |    25.695 ns |  0.1457 ns |  0.1216 ns |    25.634 ns |    25.978 ns |  4.01 |    0.02 |         - |          NA |
| &#39;Serialize prepared int + string generic Avro record&#39;          | DefaultJob | Default         | 16           |    58.911 ns |  0.2655 ns |  0.2354 ns |    58.834 ns |    59.503 ns |  9.20 |    0.05 |         - |          NA |
| &#39;Serialize rule-free record with inline validation enabled&#39;    | DefaultJob | Default         | 16           |    42.618 ns |  0.2821 ns |  0.2500 ns |    42.561 ns |    43.145 ns |  6.66 |    0.05 |         - |          NA |
| &#39;Serialize rule-free record with validation and rule executor&#39; | DefaultJob | Default         | 16           |    83.870 ns |  0.3212 ns |  0.2682 ns |    83.822 ns |    84.343 ns | 13.10 |    0.06 |         - |          NA |
| &#39;Serialize nullable-int array generic Avro record&#39;             | DefaultJob | Default         | 16           |    82.783 ns |  0.4011 ns |  0.3349 ns |    82.639 ns |    83.534 ns | 12.93 |    0.07 |         - |          NA |
| &#39;Serialize nullable-int Collection&lt;T&gt; generic Avro record&#39;     | DefaultJob | Default         | 16           |    97.509 ns |  0.0979 ns |  0.0868 ns |    97.489 ns |    97.714 ns | 15.24 |    0.06 |         - |          NA |
| &#39;Serialize scalar-union generic Avro record&#39;                   | DefaultJob | Default         | 16           |    39.933 ns |  0.1303 ns |  0.1155 ns |    39.891 ns |    40.204 ns |  6.24 |    0.03 |         - |          NA |
| &#39;Serialize nullable-string non-generic collection&#39;             | DefaultJob | Default         | 16           |   118.249 ns |  0.9408 ns |  0.8800 ns |   117.845 ns |   119.907 ns | 18.48 |    0.15 |         - |          NA |
| &#39;Serialize dictionary-map generic Avro record&#39;                 | DefaultJob | Default         | 16           |   106.609 ns |  0.5437 ns |  0.4820 ns |   106.388 ns |   107.787 ns | 16.66 |    0.10 |         - |          NA |
| &#39;Serialize conditional-logical union fallback&#39;                 | DefaultJob | Default         | 16           |    56.704 ns |  0.0745 ns |  0.0661 ns |    56.680 ns |    56.836 ns |  8.86 |    0.03 |         - |          NA |
| &#39;Serialize value-logical union string list&#39;                    | DefaultJob | Default         | 16           |   112.588 ns |  0.4080 ns |  0.3617 ns |   112.527 ns |   113.144 ns | 17.59 |    0.09 |         - |          NA |
| &#39;Serialize non-generic nested-record collection&#39;               | DefaultJob | Default         | 16           |    56.438 ns |  0.2775 ns |  0.2460 ns |    56.467 ns |    56.918 ns |  8.82 |    0.05 |         - |          NA |
| &#39;Serialize generic nested-record list&#39;                         | DefaultJob | Default         | 16           |    59.009 ns |  0.3371 ns |  0.3153 ns |    58.866 ns |    59.680 ns |  9.22 |    0.06 |         - |          NA |
| &#39;Serialize prepared SpecificRecord (int + string)&#39;             | DefaultJob | Default         | 16           |    37.734 ns |  0.1552 ns |  0.1296 ns |    37.671 ns |    38.016 ns |  5.90 |    0.03 |         - |          NA |
| &#39;Serialize alternating small/large generic Avro records&#39;       | DefaultJob | Default         | 16           |   231.854 ns |  0.6140 ns |  0.4794 ns |   231.805 ns |   233.006 ns | 36.23 |    0.15 |         - |          NA |
|                                                                |            |                 |              |              |            |            |              |              |       |         |           |             |
| &#39;Prepare newly parsed equivalent schema beyond strong cache&#39;   | Job-CNUJVU | 1               | 1            |   230.679 ns | 15.7214 ns | 46.3548 ns |   222.212 ns |   342.286 ns |     ? |       ? |      40 B |           ? |
| &#39;Prepare three rotating logical schemas beyond strong cache&#39;   | Job-CNUJVU | 1               | 1            |   331.773 ns |  6.5655 ns |  8.0631 ns |   328.036 ns |   346.044 ns |     ? |       ? |      41 B |           ? |
| &#39;Prepare first-seen generic Avro schema beyond strong cache&#39;   | Job-CNUJVU | 1               | 1            | 3,095.627 ns | 28.0095 ns | 24.8297 ns | 3,093.664 ns | 3,148.032 ns |     ? |       ? |    5042 B |           ? |
| &#39;Serialize alternating exact generic schemas&#39;                  | Job-CNUJVU | 1               | 1            |    32.132 ns |  1.7376 ns |  4.9854 ns |    31.251 ns |    41.595 ns |     ? |       ? |         - |           ? |

| Method                                 | Mean         | Error       | StdDev     | Allocated |
|--------------------------------------- |-------------:|------------:|-----------:|----------:|
| SerializeCached                        |    22.552 ns |   2.2437 ns |  0.1230 ns |         - |
| SerializeCachedHeader                  |    38.423 ns |  21.9835 ns |  1.2050 ns |         - |
| SerializeCachedLatestVersion           |    22.380 ns |   2.9190 ns |  0.1600 ns |         - |
| SerializeCachedWithInlineValidation    | 9,205.219 ns | 325.8271 ns | 17.8597 ns |         - |
| SerializeCachedWithoutInlineValidation | 1,694.904 ns | 309.0902 ns | 16.9423 ns |         - |
| PrepareCached                          |     4.608 ns |   0.0808 ns |  0.0044 ns |         - |

| Method                                 | Categories | Mean           | Error         | StdDev        | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|--------------------------------------- |----------- |---------------:|--------------:|--------------:|------:|--------:|-------:|----------:|------------:|
| &#39;Serialize 100 Messages (key+value)&#39;   | Batch      |   4,636.138 ns |    57.1459 ns |    34.0066 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;Serialize JSON (custom encoder)&#39;      | Json       |      63.952 ns |     1.0355 ns |     0.6162 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (alternating options)&#39; | Json       |      68.757 ns |     1.4417 ns |     0.8579 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (2 MiB object)&#39;        | Json       | 129,967.032 ns | 2,557.0508 ns | 1,521.6599 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (2 MiB then small)&#39;    | Json       |  64,971.522 ns |   517.2683 ns |   270.5413 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;Serialize String (10 chars)&#39;          | Scalar     |       5.892 ns |     0.0665 ns |     0.0440 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize String (100 chars)&#39;         | Scalar     |       9.330 ns |     0.4441 ns |     0.2937 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize String (1000 chars)&#39;        | Scalar     |      16.415 ns |     0.1572 ns |     0.1040 ns |     ? |       ? |      - |         - |           ? |
| &#39;Deserialize String&#39;                   | Scalar     |      19.086 ns |     0.7363 ns |     0.4381 ns |     ? |       ? | 0.0134 |     224 B |           ? |
| &#39;Deserialize JSON String&#39;              | Scalar     |      46.843 ns |     1.3838 ns |     0.8235 ns |     ? |       ? | 0.0134 |     224 B |           ? |
| &#39;Serialize Int32&#39;                      | Scalar     |       1.926 ns |     0.0569 ns |     0.0376 ns |     ? |       ? |      - |         - |           ? |
| &#39;Serialize JSON (small object)&#39;        | Scalar     |      67.162 ns |     1.4690 ns |     0.9716 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;ReusableBufferWriter Unicode&#39;         | Unicode    |      94.065 ns |     0.6625 ns |     0.4382 ns |     ? |       ? |      - |         - |           ? |
|                                        |            |                |               |               |       |         |        |           |             |
| &#39;ArrayBufferWriter + Copy&#39;             | Writer     |      36.132 ns |     0.8766 ns |     0.5798 ns |  1.00 |    0.00 | 0.0186 |     312 B |        1.00 |
| &#39;ReusableBufferWriter Direct&#39;          | Writer     |      26.366 ns |     0.2719 ns |     0.1422 ns |  0.73 |    0.01 |      - |         - |        0.00 |

</details>

<details>
<summary>Compression — Dekaf internals</summary>

| Method                        | Mean           | Error        | StdDev       | Gen0   | Allocated |
|------------------------------ |---------------:|-------------:|-------------:|-------:|----------:|
| &#39;Snappy Compress 1KB&#39;         |       298.5 ns |     10.44 ns |      6.91 ns | 0.0029 |      48 B |
| &#39;Snappy Compress 1MB&#39;         |    97,709.3 ns |    452.47 ns |    236.65 ns |      - |      48 B |
| &#39;Snappy Decompress 1KB&#39;       |       196.5 ns |      1.48 ns |      0.88 ns | 0.0062 |     104 B |
| &#39;Snappy Decompress 1MB&#39;       |   119,917.4 ns |  2,336.37 ns |  1,545.36 ns |      - |     104 B |
| Zstd_PreCompress_1MB          | 1,863,245.0 ns | 14,981.79 ns |  9,909.53 ns |      - |         - |
| Zstd_PreCompress_5MB          | 8,392,552.2 ns | 90,014.60 ns | 53,566.25 ns |      - |         - |
| Lz4_PreCompress_1MB           |   277,704.4 ns |    548.04 ns |    286.64 ns |      - |         - |
| Lz4_PreCompress_5MB           | 1,451,435.0 ns |  4,733.94 ns |  2,817.09 ns |      - |         - |
| Snappy_PreCompress_1MB        |   155,547.3 ns |  1,623.86 ns |    966.33 ns |      - |      48 B |
| Snappy_PreCompress_5MB        |   777,018.9 ns |  5,361.82 ns |  3,190.74 ns |      - |     240 B |
| Gzip_PreCompress_1MB          | 2,137,710.8 ns | 17,140.22 ns |  8,964.67 ns |      - |     144 B |
| Brotli_PreCompress_1MB        | 1,043,340.7 ns |  2,741.26 ns |  1,631.28 ns |      - |      32 B |
| Zstd_FetchedBatchRead         |    14,763.1 ns |     16.53 ns |     10.93 ns | 0.0153 |     272 B |
| Zstd_FetchedStreamedBatchRead |    36,669.8 ns |    148.47 ns |     98.21 ns |      - |     272 B |
| Gzip_FetchedBatchRead         |    53,485.8 ns |    259.37 ns |    171.56 ns |      - |     416 B |
| Brotli_FetchedBatchRead       |    58,381.2 ns |    717.00 ns |    426.68 ns |      - |     304 B |
| Lz4_FetchedBatchRead          |    27,679.6 ns |    170.97 ns |    101.74 ns |      - |     272 B |
| Snappy_FetchedBatchRead       |    18,719.8 ns |     97.73 ns |     58.16 ns |      - |     376 B |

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