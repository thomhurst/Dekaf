using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Extensions.HealthChecks;
using Dekaf.Metadata;
using Dekaf.Producer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Dekaf.Tests.Unit.Extensions;

public class HealthCheckTests
{
    #region Consumer Health Check Tests

    [Test]
    public async Task ConsumerHealthCheck_LiveStandbyWithNoAssignment_ReturnsHealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness(),
            out IConsumerPartitions partitions,
            out _,
            out _);
        partitions.Assignment.Returns(new HashSet<TopicPartition>());

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Description).Contains("live standby");
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("Standby");
        await Assert.That(result.Data["AssignedPartitionCount"]).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerHealthCheck_LiveStandby_UsesConfiguredNoAssignmentStatus()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness(),
            out IConsumerPartitions partitions,
            out _,
            out _);
        partitions.Assignment.Returns(new HashSet<TopicPartition>());

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer,
            new DekafConsumerHealthCheckOptions { NoAssignmentStatus = HealthStatus.Degraded });

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("Standby");
    }

    [Test]
    public async Task ConsumerHealthCheck_NoLivenessWithMemberIdAndNoAssignment_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out _, out _);
        consumer.MemberId.Returns("stale-member-id");
        partitions.Assignment.Returns(new HashSet<TopicPartition>());

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("MissingGroupMembership");
    }

    [Test]
    public async Task ConsumerHealthCheck_ManualAssignmentWithConfiguredGroup_EvaluatesLag()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness() with
            {
                HasConsumerGroup = false,
                IsJoined = false,
                TimeSinceLastHeartbeat = null,
                LastHeartbeatFailure = "failure from previous group subscription"
            },
            out IConsumerPartitions partitions,
            out IConsumerPositions positions,
            out IConsumerOffsets offsets);
        var topicPartition = new TopicPartition("test-topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { topicPartition });
        positions.GetPosition(topicPartition).Returns(90L);
        offsets.QueryWatermarkOffsetsAsync(topicPartition, Arg.Any<CancellationToken>())
            .Returns(new WatermarkOffsets(0, 100));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(10L);
    }

    [Test]
    public async Task ConsumerHealthCheck_NotJoinedWithAssignment_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness() with
            {
                IsJoined = false,
                TimeSinceLastHeartbeat = null
            },
            out IConsumerPartitions partitions,
            out _,
            out _);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { new("test-topic", 0) });

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("not joined");
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("MissingGroupMembership");
    }

    [Test]
    public async Task ConsumerHealthCheck_StaleHeartbeat_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness() with
            {
                TimeSinceLastHeartbeat = TimeSpan.FromSeconds(11)
            },
            out IConsumerPartitions partitions,
            out _,
            out _);
        partitions.Assignment.Returns(new HashSet<TopicPartition>());

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("stale");
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("StaleHeartbeat");
        await Assert.That(result.Data["HeartbeatIntervalMilliseconds"]).IsEqualTo(3000d);
        await Assert.That(result.Data["HeartbeatStaleThresholdMilliseconds"]).IsEqualTo(9000d);
    }

    [Test]
    public async Task ConsumerHealthCheck_CoordinatorFailure_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness() with
            {
                LastHeartbeatFailure = "Coordinator unavailable"
            },
            out IConsumerPartitions partitions,
            out _,
            out _);
        partitions.Assignment.Returns(new HashSet<TopicPartition>());

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("Coordinator unavailable");
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("CoordinatorFailure");
    }

    [Test]
    public async Task ConsumerHealthCheck_StoppedConsumer_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness() with
            {
                IsStopped = true
            },
            out IConsumerPartitions partitions,
            out _,
            out _);
        partitions.Assignment.Returns(new HashSet<TopicPartition>());

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("stopped");
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("Stopped");
    }

    [Test]
    public async Task ConsumerHealthCheck_LowLag_ReturnsHealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness(),
            out IConsumerPartitions partitions,
            out IConsumerPositions positions,
            out IConsumerOffsets offsets);
        var tp = new TopicPartition("test-topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp });
        positions.GetPosition(tp).Returns(90L);
        offsets.QueryWatermarkOffsetsAsync(tp, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 100));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(10L);
    }

    [Test]
    public async Task ConsumerHealthCheck_ModerateLag_ReturnsDegraded()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp = new TopicPartition("test-topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp });
        positions.GetPosition(tp).Returns(0L);
        offsets.QueryWatermarkOffsetsAsync(tp, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 5000));

        var options = new DekafConsumerHealthCheckOptions
        {
            DegradedThreshold = 1000,
            UnhealthyThreshold = 10000
        };

        var healthCheck = new DekafConsumerHealthCheck<string, string>(consumer, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(5000L);
    }

    [Test]
    public async Task ConsumerHealthCheck_HighLag_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp = new TopicPartition("test-topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp });
        positions.GetPosition(tp).Returns(0L);
        offsets.QueryWatermarkOffsetsAsync(tp, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 50000));

        var options = new DekafConsumerHealthCheckOptions
        {
            DegradedThreshold = 1000,
            UnhealthyThreshold = 10000
        };

        var healthCheck = new DekafConsumerHealthCheck<string, string>(consumer, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(50000L);
    }

    [Test]
    public async Task ConsumerHealthCheck_MultiplePartitions_ReportsMaxLag()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp0 = new TopicPartition("test-topic", 0);
        var tp1 = new TopicPartition("test-topic", 1);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp0, tp1 });
        positions.GetPosition(tp0).Returns(90L);
        offsets.QueryWatermarkOffsetsAsync(tp0, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 100));
        positions.GetPosition(tp1).Returns(0L);
        offsets.QueryWatermarkOffsetsAsync(tp1, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 2000));

        var options = new DekafConsumerHealthCheckOptions
        {
            DegradedThreshold = 1000,
            UnhealthyThreshold = 10000
        };

        var healthCheck = new DekafConsumerHealthCheck<string, string>(consumer, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(2000L);
    }

    [Test]
    public async Task ConsumerHealthCheck_NullPosition_SkipsPartition()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp0 = new TopicPartition("test-topic", 0);
        var tp1 = new TopicPartition("test-topic", 1);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp0, tp1 });
        positions.GetPosition(tp0).Returns((long?)null);
        positions.GetPosition(tp1).Returns(95L);
        offsets.QueryWatermarkOffsetsAsync(tp1, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 100));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(5L);
    }

    [Test]
    [Arguments(-2L)]
    [Arguments(-1L)]
    public async Task ConsumerHealthCheck_SeekSentinelPosition_SkipsPartition(long sentinel)
    {
        // SeekToBeginning/SeekToEnd leave the ListOffsets sentinel in the position until the
        // next fetch resolves it; High - sentinel would report a false lag of High + 1 or 2.
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp0 = new TopicPartition("test-topic", 0);
        var tp1 = new TopicPartition("test-topic", 1);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp0, tp1 });
        positions.GetPosition(tp0).Returns(sentinel);
        offsets.QueryWatermarkOffsetsAsync(tp0, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 500_000));
        positions.GetPosition(tp1).Returns(95L);
        offsets.QueryWatermarkOffsetsAsync(tp1, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 100));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(5L);
        await Assert.That(result.Data["MeasuredPartitionCount"]).IsEqualTo(1);
        await Assert.That(result.Data.ContainsKey("test-topic[0]")).IsFalse();
        await offsets.DidNotReceive().QueryWatermarkOffsetsAsync(tp0, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerHealthCheck_AllSentinelPositions_ReturnsDegraded()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out _);
        var tp0 = new TopicPartition("test-topic", 0);
        var tp1 = new TopicPartition("test-topic", 1);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp0, tp1 });
        positions.GetPosition(tp0).Returns(-2L);
        positions.GetPosition(tp1).Returns(-1L);

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Data["MeasuredPartitionCount"]).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerHealthCheck_AllNullPositions_ReturnsDegraded()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out _);
        var tp0 = new TopicPartition("test-topic", 0);
        var tp1 = new TopicPartition("test-topic", 1);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp0, tp1 });
        positions.GetPosition(tp0).Returns((long?)null);
        positions.GetPosition(tp1).Returns((long?)null);

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Description).Contains("has not yet consumed any messages");
        await Assert.That(result.Data["AssignedPartitionCount"]).IsEqualTo(2);
        await Assert.That(result.Data["MeasuredPartitionCount"]).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerHealthCheck_TimesOut_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp = new TopicPartition("test-topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp });
        positions.GetPosition(tp).Returns(90L);
        offsets.QueryWatermarkOffsetsAsync(tp, Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                CancellationToken token = callInfo.Arg<CancellationToken>()!;
                var tcs = new TaskCompletionSource<WatermarkOffsets>();
                token.Register(() => tcs.TrySetCanceled(token));
                return new ValueTask<WatermarkOffsets>(tcs.Task);
            });

        var options = new DekafConsumerHealthCheckOptions
        {
            Timeout = TimeSpan.FromMilliseconds(50)
        };

        var healthCheck = new DekafConsumerHealthCheck<string, string>(consumer, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("timed out");
    }

    [Test]
    public async Task ConsumerHealthCheck_ExceptionThrown_ReturnsUnhealthy()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out _, out _);
        partitions.Assignment.Throws(new InvalidOperationException("Consumer disposed"));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Exception).IsNotNull();
    }

    [Test]
    public async Task ConsumerHealthCheck_NegativeLag_ClampsToZero()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp = new TopicPartition("test-topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp });
        positions.GetPosition(tp).Returns(200L);
        offsets.QueryWatermarkOffsetsAsync(tp, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 100));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(0L);
    }

    [Test]
    public async Task ConsumerHealthCheck_NullConsumer_ThrowsArgumentNullException()
    {
        await Assert.That(() => new DekafConsumerHealthCheck<string, string>(
            null!, new DekafConsumerHealthCheckOptions()))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task ConsumerHealthCheck_NullOptions_ThrowsArgumentNullException()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();

        await Assert.That(() => new DekafConsumerHealthCheck<string, string>(
            consumer, null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task ConsumerHealthCheck_DegradedThresholdEqualToUnhealthy_ThrowsArgumentException()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();
        var options = new DekafConsumerHealthCheckOptions
        {
            DegradedThreshold = 1000,
            UnhealthyThreshold = 1000
        };

        await Assert.That(() => new DekafConsumerHealthCheck<string, string>(consumer, options))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task ConsumerHealthCheck_DegradedThresholdGreaterThanUnhealthy_ThrowsArgumentException()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();
        var options = new DekafConsumerHealthCheckOptions
        {
            DegradedThreshold = 10000,
            UnhealthyThreshold = 1000
        };

        await Assert.That(() => new DekafConsumerHealthCheck<string, string>(consumer, options))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task ConsumerHealthCheck_InvalidNoAssignmentStatus_ThrowsArgumentOutOfRangeException()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();
        var options = new DekafConsumerHealthCheckOptions
        {
            NoAssignmentStatus = (HealthStatus)int.MaxValue
        };

        await Assert.That(() => new DekafConsumerHealthCheck<string, string>(consumer, options))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ConsumerHealthCheck_PartialNullPositions_ReportsBothPartitionCounts()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp0 = new TopicPartition("test-topic", 0);
        var tp1 = new TopicPartition("test-topic", 1);
        var tp2 = new TopicPartition("test-topic", 2);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp0, tp1, tp2 });
        positions.GetPosition(tp0).Returns(90L);
        positions.GetPosition(tp1).Returns((long?)null);
        positions.GetPosition(tp2).Returns(95L);
        offsets.QueryWatermarkOffsetsAsync(tp0, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 100));
        offsets.QueryWatermarkOffsetsAsync(tp2, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 100));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["AssignedPartitionCount"]).IsEqualTo(3);
        await Assert.That(result.Data["MeasuredPartitionCount"]).IsEqualTo(2);
    }

    #endregion

    #region Producer Health Check Tests

    [Test]
    public async Task ProducerHealthCheck_FlushSucceeds_ReturnsHealthy()
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        var healthCheck = new DekafProducerHealthCheck<string, string>(
            producer, new DekafProducerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Description).IsEqualTo(
            "Producer flush checkpoint completed. Delivery outcomes and broker connectivity are not checked.");
    }

    [Test]
    public async Task ProducerHealthCheck_FlushRecovers_DoesNotLatchFailure()
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(Arg.Any<CancellationToken>()).Returns(
            _ => ValueTask.FromException(new InvalidOperationException("flush failed")),
            _ => ValueTask.CompletedTask);
        var healthCheck = new DekafProducerHealthCheck<string, string>(
            producer, new DekafProducerHealthCheckOptions());

        HealthCheckResult failed = await healthCheck.CheckHealthAsync(CreateContext());
        HealthCheckResult recovered = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(failed.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(recovered.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(recovered.Exception).IsNull();
    }

    [Test]
    public async Task ProducerHealthCheck_FlushThrows_ReturnsUnhealthy()
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(Task.FromException(new InvalidOperationException("Connection lost"))));

        var healthCheck = new DekafProducerHealthCheck<string, string>(
            producer, new DekafProducerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Exception).IsNotNull();
    }

    [Test]
    public async Task ProducerHealthCheck_FlushTimesOut_ReturnsUnhealthy()
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                CancellationToken token = callInfo.Arg<CancellationToken>()!;
                return new ValueTask(Task.Delay(TimeSpan.FromSeconds(30), token));
            });

        var options = new DekafProducerHealthCheckOptions
        {
            Timeout = TimeSpan.FromMilliseconds(50)
        };

        var healthCheck = new DekafProducerHealthCheck<string, string>(producer, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("timed out");
    }

    [Test]
    public async Task ProducerHealthCheck_NullProducer_ThrowsArgumentNullException()
    {
        await Assert.That(() => new DekafProducerHealthCheck<string, string>(
            null!, new DekafProducerHealthCheckOptions()))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task ProducerHealthCheck_NullOptions_ThrowsArgumentNullException()
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();

        await Assert.That(() => new DekafProducerHealthCheck<string, string>(
            producer, null!))
            .Throws<ArgumentNullException>();
    }

    #endregion

    #region Broker Health Check Tests

    [Test]
    public async Task BrokerHealthCheck_ClusterReachable_ReturnsHealthy()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(new ClusterDescription
            {
                ClusterId = "test-cluster",
                ControllerId = 1,
                Nodes =
                [
                    new BrokerNode { NodeId = 1, Host = "broker1", Port = 9092 },
                    new BrokerNode { NodeId = 2, Host = "broker2", Port = 9092 }
                ]
            });

        var options = new DekafBrokerHealthCheckOptions();

        var healthCheck = new DekafBrokerHealthCheck(adminClient, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["BrokerCount"]).IsEqualTo(2);
        await Assert.That(result.Data["ClusterId"]).IsEqualTo("test-cluster");
    }

    [Test]
    public async Task BrokerHealthCheck_NoBrokers_ReturnsUnhealthy()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(new ClusterDescription
            {
                ClusterId = "test-cluster",
                ControllerId = -1,
                Nodes = []
            });

        var options = new DekafBrokerHealthCheckOptions();

        var healthCheck = new DekafBrokerHealthCheck(adminClient, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("no brokers");
    }

    [Test]
    public async Task BrokerHealthCheck_ConnectionFails_ReturnsUnhealthy()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ClusterDescription>(
                Task.FromException<ClusterDescription>(new InvalidOperationException("Connection refused"))));

        var options = new DekafBrokerHealthCheckOptions();

        var healthCheck = new DekafBrokerHealthCheck(adminClient, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Exception).IsNotNull();
    }

    [Test]
    public async Task BrokerHealthCheck_TimesOut_ReturnsUnhealthy()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                CancellationToken token = callInfo.Arg<CancellationToken>()!;
                var tcs = new TaskCompletionSource<ClusterDescription>();
                token.Register(() => tcs.TrySetCanceled(token));
                return new ValueTask<ClusterDescription>(tcs.Task);
            });

        var options = new DekafBrokerHealthCheckOptions
        {
            Timeout = TimeSpan.FromMilliseconds(50)
        };

        var healthCheck = new DekafBrokerHealthCheck(adminClient, options);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(result.Description).Contains("timed out");
    }

    [Test]
    public async Task BrokerHealthCheck_NullAdminClient_ThrowsArgumentNullException()
    {
        var options = new DekafBrokerHealthCheckOptions();

        await Assert.That(() => new DekafBrokerHealthCheck(null!, options))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task BrokerHealthCheck_NullOptions_ThrowsArgumentNullException()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();

        await Assert.That(() => new DekafBrokerHealthCheck(adminClient, null!))
            .Throws<ArgumentNullException>();
    }

    #endregion

    #region Extension Method Registration Tests

    [Test]
    public async Task AddDekafConsumerHealthCheck_RegistersHealthCheck()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IKafkaConsumer<string, string>>());

        services.AddHealthChecks()
            .AddDekafConsumerHealthCheck<string, string>();

        var registration = services
            .Where(d => d.ServiceType == typeof(IHealthCheck) ||
                        d.ImplementationType?.Name.Contains("HealthCheck") == true)
            .ToList();

        // Health check registrations are stored internally in IOptions<HealthCheckServiceOptions>
        // Verify by building the service provider and resolving
        ServiceProvider provider = services.BuildServiceProvider();
        Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions> options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>();

        await Assert.That(options.Value.Registrations.Count).IsEqualTo(1);
        await Assert.That(options.Value.Registrations.First().Name).IsEqualTo("dekaf-consumer");
    }

    [Test]
    public async Task AddDekafConsumerHealthCheck_CustomName_UsesProvidedName()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IKafkaConsumer<string, string>>());

        services.AddHealthChecks()
            .AddDekafConsumerHealthCheck<string, string>(name: "my-consumer-check");

        ServiceProvider provider = services.BuildServiceProvider();
        Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions> options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>();

        await Assert.That(options.Value.Registrations.First().Name).IsEqualTo("my-consumer-check");
    }

    [Test]
    public async Task AddDekafProducerHealthCheck_RegistersHealthCheck()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IKafkaProducer<string, string>>());

        services.AddHealthChecks()
            .AddDekafProducerHealthCheck<string, string>();

        ServiceProvider provider = services.BuildServiceProvider();
        Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions> options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>();

        await Assert.That(options.Value.Registrations.Count).IsEqualTo(1);
        await Assert.That(options.Value.Registrations.First().Name).IsEqualTo("dekaf-producer");
    }

    [Test]
    public async Task AddDekafBrokerHealthCheck_RegistersHealthCheck()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IAdminClient>());

        services.AddHealthChecks()
            .AddDekafBrokerHealthCheck();

        ServiceProvider provider = services.BuildServiceProvider();
        Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions> options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>();

        await Assert.That(options.Value.Registrations.Count).IsEqualTo(1);
        await Assert.That(options.Value.Registrations.First().Name).IsEqualTo("dekaf-broker");
    }

    [Test]
    public async Task AddDekafBrokerHealthCheck_CustomName_UsesProvidedName()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IAdminClient>());

        services.AddHealthChecks()
            .AddDekafBrokerHealthCheck(name: "my-broker-check");

        ServiceProvider provider = services.BuildServiceProvider();
        Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions> options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>();

        await Assert.That(options.Value.Registrations.First().Name).IsEqualTo("my-broker-check");
    }

    [Test]
    public async Task AllHealthChecks_CanBeRegisteredTogether()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IKafkaConsumer<string, string>>());
        services.AddSingleton(Substitute.For<IKafkaProducer<string, string>>());
        services.AddSingleton(Substitute.For<IAdminClient>());

        services.AddHealthChecks()
            .AddDekafConsumerHealthCheck<string, string>()
            .AddDekafProducerHealthCheck<string, string>()
            .AddDekafBrokerHealthCheck();

        ServiceProvider provider = services.BuildServiceProvider();
        Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions> options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>();

        await Assert.That(options.Value.Registrations.Count).IsEqualTo(3);
    }

    #endregion

    #region Options Default Value Tests

    [Test]
    public async Task ConsumerHealthCheckOptions_DefaultValues()
    {
        var options = new DekafConsumerHealthCheckOptions();

        await Assert.That(options.DegradedThreshold).IsEqualTo(1000L);
        await Assert.That(options.UnhealthyThreshold).IsEqualTo(10000L);
        await Assert.That(options.Timeout).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(options.NoAssignmentStatus).IsEqualTo(HealthStatus.Healthy);
    }

    [Test]
    public async Task ProducerHealthCheckOptions_DefaultValues()
    {
        var options = new DekafProducerHealthCheckOptions();

        await Assert.That(options.Timeout).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task BrokerHealthCheckOptions_DefaultTimeout()
    {
        var options = new DekafBrokerHealthCheckOptions();

        await Assert.That(options.Timeout).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    #endregion

    #region Timeout Validation Tests

    private const long MaximumTimeoutMilliseconds = uint.MaxValue - 1L;

    public static IEnumerable<TimeSpan> InvalidTimeouts()
    {
        yield return TimeSpan.Zero;
        yield return TimeSpan.FromTicks(-1);
        yield return TimeSpan.FromSeconds(-5);
        yield return TimeSpan.FromMilliseconds(MaximumTimeoutMilliseconds + 1);
        yield return TimeSpan.FromDays(60);
        yield return TimeSpan.MaxValue;
    }

    public static IEnumerable<TimeSpan> ValidTimeouts()
    {
        yield return TimeSpan.FromMilliseconds(1);
        yield return TimeSpan.FromMilliseconds(MaximumTimeoutMilliseconds);
        yield return Timeout.InfiniteTimeSpan;
    }

    [Test]
    [MethodDataSource(nameof(InvalidTimeouts))]
    public async Task ConsumerHealthCheck_InvalidTimeout_IsRejected(TimeSpan timeout)
    {
        var options = new DekafConsumerHealthCheckOptions { Timeout = timeout };
        IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

        await Assert.That(() => builder.AddDekafConsumerHealthCheck<string, string>(options: options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
        await Assert.That(() => builder.AddDekafConsumerHealthCheck<string, string>("key", "keyed", options: options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
        await Assert.That(() => new DekafConsumerHealthCheck<string, string>(Substitute.For<IKafkaConsumer<string, string>>(), options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
    }

    [Test]
    [MethodDataSource(nameof(ValidTimeouts))]
    public async Task ConsumerHealthCheck_ValidTimeout_IsAccepted(TimeSpan timeout)
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var partition = new TopicPartition("topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { partition });
        positions.GetPosition(partition).Returns(100L);
        offsets.QueryWatermarkOffsetsAsync(partition, Arg.Any<CancellationToken>())
            .Returns(new WatermarkOffsets(0, 100));
        var options = new DekafConsumerHealthCheckOptions { Timeout = timeout };
        IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

        builder.AddDekafConsumerHealthCheck<string, string>(options: options);
        builder.AddDekafConsumerHealthCheck<string, string>("key", "keyed", options: options);
        HealthCheckResult result = await new DekafConsumerHealthCheck<string, string>(consumer, options)
            .CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
    }

    [Test]
    [MethodDataSource(nameof(InvalidTimeouts))]
    public async Task ProducerHealthCheck_InvalidTimeout_IsRejected(TimeSpan timeout)
    {
        var options = new DekafProducerHealthCheckOptions { Timeout = timeout };
        IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

        await Assert.That(() => builder.AddDekafProducerHealthCheck<string, string>(options: options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
        await Assert.That(() => builder.AddDekafProducerHealthCheck<string, string>("key", "keyed", options: options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
        await Assert.That(() => new DekafProducerHealthCheck<string, string>(Substitute.For<IKafkaProducer<string, string>>(), options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
    }

    [Test]
    [MethodDataSource(nameof(ValidTimeouts))]
    public async Task ProducerHealthCheck_ValidTimeout_IsAccepted(TimeSpan timeout)
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        var options = new DekafProducerHealthCheckOptions { Timeout = timeout };
        IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

        builder.AddDekafProducerHealthCheck<string, string>(options: options);
        builder.AddDekafProducerHealthCheck<string, string>("key", "keyed", options: options);
        HealthCheckResult result = await new DekafProducerHealthCheck<string, string>(producer, options)
            .CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
    }

    [Test]
    [MethodDataSource(nameof(InvalidTimeouts))]
    public async Task BrokerHealthCheck_InvalidTimeout_IsRejected(TimeSpan timeout)
    {
        var options = new DekafBrokerHealthCheckOptions { Timeout = timeout };
        IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

        await Assert.That(() => builder.AddDekafBrokerHealthCheck(options: options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
        await Assert.That(() => builder.AddDekafBrokerHealthCheck("key", "keyed", options: options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
        await Assert.That(() => new DekafBrokerHealthCheck(Substitute.For<IAdminClient>(), options))
            .Throws<ArgumentOutOfRangeException>().WithParameterName("Timeout");
    }

    [Test]
    [MethodDataSource(nameof(ValidTimeouts))]
    public async Task BrokerHealthCheck_ValidTimeout_IsAccepted(TimeSpan timeout)
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>()).Returns(new ClusterDescription
        {
            ClusterId = "cluster",
            ControllerId = 1,
            Nodes = [new BrokerNode { NodeId = 1, Host = "localhost", Port = 9092 }]
        });
        var options = new DekafBrokerHealthCheckOptions { Timeout = timeout };
        IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

        builder.AddDekafBrokerHealthCheck(options: options);
        builder.AddDekafBrokerHealthCheck("key", "keyed", options: options);
        HealthCheckResult result = await new DekafBrokerHealthCheck(adminClient, options)
            .CheckHealthAsync(CreateContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
    }

    #endregion

    #region Failure Status Tests

    [Test]
    public async Task BrokerHealthCheck_ConnectionFails_ReportsConfiguredFailureStatus()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ClusterDescription>(
                Task.FromException<ClusterDescription>(new InvalidOperationException("Connection refused"))));

        var healthCheck = new DekafBrokerHealthCheck(adminClient, new DekafBrokerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext(HealthStatus.Degraded));

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Exception).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task BrokerHealthCheck_NoBrokers_ReportsConfiguredFailureStatus()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(new ClusterDescription { ClusterId = "test-cluster", ControllerId = -1, Nodes = [] });

        var healthCheck = new DekafBrokerHealthCheck(adminClient, new DekafBrokerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext(HealthStatus.Degraded));

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Data["BrokerCount"]).IsEqualTo(0);
    }

    [Test]
    public async Task BrokerHealthCheck_TimesOut_ReportsConfiguredFailureStatus()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                CancellationToken token = callInfo.Arg<CancellationToken>()!;
                var tcs = new TaskCompletionSource<ClusterDescription>();
                token.Register(() => tcs.TrySetCanceled(token));
                return new ValueTask<ClusterDescription>(tcs.Task);
            });

        var healthCheck = new DekafBrokerHealthCheck(
            adminClient, new DekafBrokerHealthCheckOptions { Timeout = TimeSpan.FromMilliseconds(50) });

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext(HealthStatus.Degraded));

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Description).Contains("timed out");
    }

    [Test]
    public async Task ProducerHealthCheck_FlushThrows_ReportsConfiguredFailureStatus()
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(Task.FromException(new InvalidOperationException("Connection lost"))));

        var healthCheck = new DekafProducerHealthCheck<string, string>(
            producer, new DekafProducerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext(HealthStatus.Degraded));

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Exception).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task ConsumerHealthCheck_StoppedConsumer_ReportsConfiguredFailureStatus()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(
            LiveGroupLiveness() with
            {
                IsStopped = true
            },
            out IConsumerPartitions partitions,
            out _,
            out _);
        partitions.Assignment.Returns(new HashSet<TopicPartition>());

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext(HealthStatus.Degraded));

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Data["ConsumerState"]).IsEqualTo("Stopped");
    }

    [Test]
    public async Task ConsumerHealthCheck_HighLag_ReportsConfiguredFailureStatus()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out IConsumerPositions positions, out IConsumerOffsets offsets);
        var tp = new TopicPartition("test-topic", 0);
        partitions.Assignment.Returns(new HashSet<TopicPartition> { tp });
        positions.GetPosition(tp).Returns(0L);
        offsets.QueryWatermarkOffsetsAsync(tp, Arg.Any<CancellationToken>()).Returns(new WatermarkOffsets(0, 50000));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext(HealthStatus.Degraded));

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Description).Contains("unhealthy threshold");
    }

    [Test]
    public async Task ConsumerHealthCheck_ExceptionThrown_ReportsConfiguredFailureStatus()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute(out IConsumerPartitions partitions, out _, out _);
        partitions.Assignment.Throws(new InvalidOperationException("Consumer disposed"));

        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(CreateContext(HealthStatus.Degraded));

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Exception).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task HealthCheck_ContextWithoutRegistration_ReportsUnhealthy()
    {
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(Task.FromException(new InvalidOperationException("Connection lost"))));

        var healthCheck = new DekafProducerHealthCheck<string, string>(
            producer, new DekafProducerHealthCheckOptions());

        HealthCheckResult result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
    }

    [Test]
    public async Task HealthCheckService_FailingChecks_ReportRegisteredFailureStatus()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.DescribeClusterAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ClusterDescription>(
                Task.FromException<ClusterDescription>(new InvalidOperationException("Connection refused"))));
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(Task.FromException(new InvalidOperationException("Connection lost"))));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(adminClient);
        services.AddSingleton(producer);
        services.AddHealthChecks()
            .AddDekafBrokerHealthCheck(failureStatus: HealthStatus.Degraded)
            .AddDekafProducerHealthCheck<string, string>();
        await using ServiceProvider provider = services.BuildServiceProvider();

        HealthReport report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        await Assert.That(report.Entries["dekaf-broker"].Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(report.Entries["dekaf-producer"].Status).IsEqualTo(HealthStatus.Unhealthy);
    }

    #endregion

    #region Helpers

    private static IKafkaConsumer<string, string> CreateConsumerSubstitute(
        out IConsumerPartitions partitions,
        out IConsumerPositions positions,
        out IConsumerOffsets offsets)
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();
        partitions = Substitute.For<IConsumerPartitions>();
        positions = Substitute.For<IConsumerPositions>();
        offsets = Substitute.For<IConsumerOffsets>();

        consumer.Partitions.Returns(partitions);
        consumer.Positions.Returns(positions);
        consumer.Offsets.Returns(offsets);

        return consumer;
    }

    private static IKafkaConsumer<string, string> CreateConsumerSubstitute(
        ConsumerGroupLiveness groupLiveness,
        out IConsumerPartitions partitions,
        out IConsumerPositions positions,
        out IConsumerOffsets offsets)
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IConsumerGroupLiveness>();
        ((IConsumerGroupLiveness)consumer).GroupLiveness.Returns(groupLiveness);
        partitions = Substitute.For<IConsumerPartitions>();
        positions = Substitute.For<IConsumerPositions>();
        offsets = Substitute.For<IConsumerOffsets>();

        consumer.Partitions.Returns(partitions);
        consumer.Positions.Returns(positions);
        consumer.Offsets.Returns(offsets);

        return consumer;
    }

    private static ConsumerGroupLiveness LiveGroupLiveness()
    {
        return new(
            HasConsumerGroup: true,
            IsJoined: true,
            IsStopped: false,
            TimeSinceLastHeartbeat: TimeSpan.FromSeconds(1),
            HeartbeatInterval: TimeSpan.FromSeconds(3),
            LastHeartbeatFailure: null);
    }

    private static HealthCheckContext CreateContext(HealthStatus? failureStatus = null)
    {
        return new HealthCheckContext
        {
            Registration = new HealthCheckRegistration(
                "test",
                Substitute.For<IHealthCheck>(),
                failureStatus,
                null)
        };
    }

    #endregion
}
