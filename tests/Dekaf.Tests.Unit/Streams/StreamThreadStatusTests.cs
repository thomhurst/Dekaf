using Dekaf.Serialization;
using Dekaf.Streams;
using Dekaf.Streams.Internal.Runtime;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamThreadStatusTests
{
    [Test]
    [Arguments(new[] { StreamsGroupStatusCode.AssignmentDelayed }, LogLevel.Information)]
    [Arguments(new[] { StreamsGroupStatusCode.MissingInternalTopics }, LogLevel.Information)]
    [Arguments(new[] { StreamsGroupStatusCode.MissingInternalTopics, StreamsGroupStatusCode.AssignmentDelayed }, LogLevel.Information)]
    [Arguments(new[] { StreamsGroupStatusCode.MissingSourceTopics }, LogLevel.Warning)]
    [Arguments(new[] { StreamsGroupStatusCode.IncorrectlyPartitionedTopics }, LogLevel.Warning)]
    [Arguments(new[] { StreamsGroupStatusCode.MissingSourceTopics, StreamsGroupStatusCode.AssignmentDelayed }, LogLevel.Warning)]
    [Arguments(new[] { StreamsGroupStatusCode.AssignmentDelayed, StreamsGroupStatusCode.MissingSourceTopics }, LogLevel.Warning)]
    [Arguments(new[] { StreamsGroupStatusCode.MissingInternalTopics, StreamsGroupStatusCode.IncorrectlyPartitionedTopics }, LogLevel.Warning)]
    [Arguments(new[] { StreamsGroupStatusCode.IncorrectlyPartitionedTopics, StreamsGroupStatusCode.MissingInternalTopics, StreamsGroupStatusCode.AssignmentDelayed }, LogLevel.Warning)]
    public async Task ObserveStatus_WarnsOnlyWhenTheUserMustFixSomething(StreamsGroupStatusCode[] codes, LogLevel expected)
    {
        var logger = new CapturingLogger();
        StreamThread thread = CreateThread(logger);
        StreamsGroupStatus[] statuses = codes.Select(code => Status(code, "Detail.")).ToArray();

        thread.ObserveStatus(statuses);
        thread.ObserveStatus(statuses);

        // An unchanged status is logged once.
        (LogLevel level, string message) = await Assert.That(logger.Messages).HasSingleItem();
        await Assert.That(level).IsEqualTo(expected);
        foreach (StreamsGroupStatusCode code in codes)
        {
            await Assert.That(message).Contains($"{code}: Detail");
        }
    }

    [Test]
    [Arguments("Assignment delayed.")]
    [Arguments("Assignment delayed")]
    public async Task ObserveStatus_SeparatesDetailsWithOnePeriod(string detail)
    {
        var logger = new CapturingLogger();
        StreamThread thread = CreateThread(logger);

        thread.ObserveStatus(
        [
            Status(StreamsGroupStatusCode.MissingInternalTopics, detail),
            Status(StreamsGroupStatusCode.AssignmentDelayed, detail)
        ]);

        (_, string message) = await Assert.That(logger.Messages).HasSingleItem();
        await Assert.That(message).EndsWith(": MissingInternalTopics: Assignment delayed. AssignmentDelayed: Assignment delayed.");
    }

    private static StreamThread CreateThread(ILogger logger)
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("in", Serializers.String, Serializers.String);
        ILoggerFactory factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger(Arg.Any<string>()).Returns(logger);

        // The client is used only once the thread runs.
        return new StreamThread(
            builder.Build(),
            new StreamsConfig { BootstrapServers = "unused:9092", LoggerFactory = factory },
            client: null!,
            index: 0);
    }

    private static StreamsGroupStatus Status(StreamsGroupStatusCode code, string detail)
    {
        return new StreamsGroupStatus { StatusCode = (sbyte)code, StatusDetail = detail };
    }
}
