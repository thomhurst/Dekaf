using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Tests for the <see cref="AdaptiveFetchSizer"/> adaptive fetch sizing algorithm.
/// Validates growth when keeping up, shrinkage under memory pressure, stable zone behavior,
/// min/max bounds, and stable window count requirements.
/// </summary>
public class AdaptiveFetchSizerTests
{
    #region Growth — consumer keeping up

    [Test]
    public async Task EvaluateAndAdjust_GrowsWhenKeepingUp_AfterStableWindow()
    {
        AdaptiveFetchSizer sizer = CreateSizer();
        int initialPartitionBytes = sizer.CurrentPartitionFetchBytes;
        int initialFetchMaxBytes = sizer.CurrentFetchMaxBytes;

        // Send enough grow signals to hit the stable window (default 3)
        for (int i = 0; i < 3; i++)
        {
            sizer.EvaluateAndAdjust(0.3); // Below grow threshold of 0.5
        }

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsGreaterThan(initialPartitionBytes);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsGreaterThan(initialFetchMaxBytes);
    }

    [Test]
    public async Task EvaluateAndAdjust_DoesNotGrowBeforeStableWindow()
    {
        AdaptiveFetchSizer sizer = CreateSizer();
        int initialPartitionBytes = sizer.CurrentPartitionFetchBytes;

        // Send fewer grow signals than the stable window requires
        sizer.EvaluateAndAdjust(0.3);
        sizer.EvaluateAndAdjust(0.3);

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(initialPartitionBytes);
        await Assert.That(sizer.ConsecutiveGrowSignals).IsEqualTo(2);
    }

    [Test]
    public async Task EvaluateAndAdjust_GrowsByExpectedFactor()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            MinPartitionFetchBytes = 500_000,
            InitialPartitionFetchBytes = 1_000_000,
            InitialFetchMaxBytes = 50_000_000,
            GrowthFactor = 2.0,
            StableWindowCount = 1 // Immediate growth for testing
        };
        var sizer = new AdaptiveFetchSizer(options);

        sizer.EvaluateAndAdjust(0.3);

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(2 * 1024 * 1024);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsEqualTo(100 * 1024 * 1024);
    }

    [Test]
    public async Task EvaluateAndAdjust_MultipleGrowSteps()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            MinPartitionFetchBytes = 500_000,
            InitialPartitionFetchBytes = 1_000_000,
            MaxPartitionFetchBytes = 100_000_000,
            MinFetchMaxBytes = 5_000_000,
            InitialFetchMaxBytes = 10_000_000,
            MaxFetchMaxBytes = 1_000_000_000,
            GrowthFactor = 1.5,
            StableWindowCount = 1
        };
        var sizer = new AdaptiveFetchSizer(options);

        // Adaptive sizes stay on ArrayPool power-of-two bucket boundaries.
        sizer.EvaluateAndAdjust(0.3);
        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(2 * 1024 * 1024);

        // Next growth moves to the next bucket instead of stranding the 2 MiB tier.
        sizer.EvaluateAndAdjust(0.3);
        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(4 * 1024 * 1024);
    }

    #endregion

    #region Shrinkage — memory pressure

    [Test]
    public async Task ReportMemoryPressure_ShrinksAfterStableWindow()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 4_000_000,
            InitialFetchMaxBytes = 100_000_000,
            StableWindowCount = 3
        };
        var sizer = new AdaptiveFetchSizer(options);

        // Send enough memory-pressure signals to hit the stable window
        for (int i = 0; i < 3; i++)
        {
            sizer.ReportMemoryPressure();
        }

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsLessThan(4_000_000);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsLessThan(100_000_000);
    }

    [Test]
    public async Task ReportMemoryPressure_DoesNotShrinkBeforeStableWindow()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 4_000_000,
            StableWindowCount = 3
        };
        var sizer = new AdaptiveFetchSizer(options);

        sizer.ReportMemoryPressure();
        sizer.ReportMemoryPressure();

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(4_000_000);
        await Assert.That(sizer.ConsecutiveShrinkSignals).IsEqualTo(2);
    }

    [Test]
    public async Task ReportMemoryPressure_ShrinksByExpectedFactor()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 4_000_000,
            InitialFetchMaxBytes = 100_000_000,
            ShrinkFactor = 0.5,
            StableWindowCount = 1
        };
        var sizer = new AdaptiveFetchSizer(options);

        sizer.ReportMemoryPressure();

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(1 * 1024 * 1024);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsEqualTo(32 * 1024 * 1024);
    }

    [Test]
    [Arguments(0.3)]
    [Arguments(1.0)]
    [Arguments(10.0)]
    public async Task ReportMemoryPressure_ShrinksWhateverTheProcessingRatio(double ratio)
    {
        var sizer = new AdaptiveFetchSizer(new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 8 * 1024 * 1024,
            StableWindowCount = 3
        });

        for (int i = 0; i < 3; i++)
        {
            sizer.EvaluateAndAdjust(ratio);
            sizer.ReportMemoryPressure();
        }

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(4 * 1024 * 1024);
    }

    #endregion

    [Test]
    public async Task EvaluateAndAdjust_HighProcessingRatioAlone_DoesNotShrink()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 4_000_000,
            InitialFetchMaxBytes = 100_000_000,
            StableWindowCount = 3
        };
        var sizer = new AdaptiveFetchSizer(options);

        for (int i = 0; i < 10; i++)
        {
            sizer.EvaluateAndAdjust(10.0);
        }

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(4_000_000);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsEqualTo(100_000_000);
    }

    #region Bounds enforcement

    [Test]
    public async Task EvaluateAndAdjust_RespectsMaxPartitionFetchBytes()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 15_000_000,
            MaxPartitionFetchBytes = 16_000_000,
            GrowthFactor = 1.5,
            StableWindowCount = 1
        };
        var sizer = new AdaptiveFetchSizer(options);

        sizer.EvaluateAndAdjust(0.3); // Would grow to 22.5M but max is 16M

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(16_000_000);
    }

    [Test]
    public async Task EvaluateAndAdjust_RespectsMinPartitionFetchBytes()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 1_500_000,
            MinPartitionFetchBytes = 1_048_576,
            ShrinkFactor = 0.5,
            StableWindowCount = 1
        };
        var sizer = new AdaptiveFetchSizer(options);

        // Shrink to 750K — should clamp to min of 1048576
        sizer.ReportMemoryPressure();

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(1_048_576);
    }

    [Test]
    public async Task EvaluateAndAdjust_RespectsMaxFetchMaxBytes()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialFetchMaxBytes = 90_000_000,
            MaxFetchMaxBytes = 100_000_000,
            GrowthFactor = 1.5,
            StableWindowCount = 1
        };
        var sizer = new AdaptiveFetchSizer(options);

        sizer.EvaluateAndAdjust(0.3); // Would grow to 135M but max is 100M

        await Assert.That(sizer.CurrentFetchMaxBytes).IsEqualTo(100_000_000);
    }

    [Test]
    public async Task EvaluateAndAdjust_RespectsMinFetchMaxBytes()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialFetchMaxBytes = 2_000_000,
            MinFetchMaxBytes = 1_048_576,
            ShrinkFactor = 0.25,
            StableWindowCount = 1
        };
        var sizer = new AdaptiveFetchSizer(options);

        // Shrink to 500K — should clamp to min of 1048576
        sizer.ReportMemoryPressure();

        await Assert.That(sizer.CurrentFetchMaxBytes).IsEqualTo(1_048_576);
    }

    #endregion

    #region Stable zone — no adjustment

    [Test]
    public async Task EvaluateAndAdjust_StableZone_NoChange()
    {
        AdaptiveFetchSizer sizer = CreateSizer();
        int initialPartitionBytes = sizer.CurrentPartitionFetchBytes;
        int initialFetchMaxBytes = sizer.CurrentFetchMaxBytes;

        // Ratio above the grow threshold (0.5) — stable zone
        for (int i = 0; i < 10; i++)
        {
            sizer.EvaluateAndAdjust(1.0);
        }

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(initialPartitionBytes);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsEqualTo(initialFetchMaxBytes);
    }

    [Test]
    public async Task EvaluateAndAdjust_StableZone_ResetsCounters()
    {
        AdaptiveFetchSizer sizer = CreateSizer();

        // Accumulate 2 grow signals
        sizer.EvaluateAndAdjust(0.3);
        sizer.EvaluateAndAdjust(0.3);
        await Assert.That(sizer.ConsecutiveGrowSignals).IsEqualTo(2);

        // Enter stable zone — should reset grow counter
        sizer.EvaluateAndAdjust(1.0);
        await Assert.That(sizer.ConsecutiveGrowSignals).IsEqualTo(0);
        await Assert.That(sizer.ConsecutiveShrinkSignals).IsEqualTo(0);
    }

    #endregion

    #region Signal interruption — opposing signals reset counters

    [Test]
    public async Task EvaluateAndAdjust_HighRatioResetsGrowCounter()
    {
        AdaptiveFetchSizer sizer = CreateSizer();

        // Accumulate 2 grow signals
        sizer.EvaluateAndAdjust(0.3);
        sizer.EvaluateAndAdjust(0.3);
        await Assert.That(sizer.ConsecutiveGrowSignals).IsEqualTo(2);

        // A high ratio should stop growth without pretending memory pressure occurred.
        sizer.EvaluateAndAdjust(3.0);
        await Assert.That(sizer.ConsecutiveGrowSignals).IsEqualTo(0);
        await Assert.That(sizer.ConsecutiveShrinkSignals).IsEqualTo(0);
    }

    [Test]
    public async Task EvaluateAndAdjust_GrowSignalPreservesMemoryPressureCounter()
    {
        AdaptiveFetchSizer sizer = CreateSizer();

        // Accumulate 2 independent memory-pressure signals.
        sizer.ReportMemoryPressure();
        sizer.ReportMemoryPressure();
        await Assert.That(sizer.ConsecutiveShrinkSignals).IsEqualTo(2);

        // A grow-zone ratio must not erase sustained memory pressure.
        sizer.EvaluateAndAdjust(0.3);
        await Assert.That(sizer.ConsecutiveShrinkSignals).IsEqualTo(2);
        await Assert.That(sizer.ConsecutiveGrowSignals).IsEqualTo(1);
    }

    #endregion

    #region ReportProcessingComplete integration

    [Test]
    public async Task ReportProcessingComplete_IgnoredWithoutFetchTiming()
    {
        AdaptiveFetchSizer sizer = CreateSizerWithWindowOne();
        int initial = sizer.CurrentPartitionFetchBytes;

        // No RecordFetchStart/End called — should be a no-op
        sizer.ReportProcessingComplete(TimeSpan.FromMilliseconds(100));

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(initial);
    }

    #endregion

    #region Configuration defaults

    [Test]
    public async Task DefaultOptions_HaveSensibleValues()
    {
        var options = new AdaptiveFetchSizingOptions();

        await Assert.That(options.MinPartitionFetchBytes).IsEqualTo(1_048_576);
        await Assert.That(options.MaxPartitionFetchBytes).IsEqualTo(16 * 1024 * 1024);
        await Assert.That(options.InitialPartitionFetchBytes).IsEqualTo(1_048_576);
        await Assert.That(options.MinFetchMaxBytes).IsEqualTo(1_048_576);
        await Assert.That(options.MaxFetchMaxBytes).IsEqualTo(100 * 1024 * 1024);
        await Assert.That(options.InitialFetchMaxBytes).IsEqualTo(52_428_800);
        await Assert.That(options.GrowthFactor).IsEqualTo(1.5);
        await Assert.That(options.ShrinkFactor).IsEqualTo(0.75);
        await Assert.That(options.GrowThreshold).IsEqualTo(0.5);
#pragma warning disable CS0618 // The obsolete option keeps its default value.
        await Assert.That(options.ShrinkThreshold).IsEqualTo(2.0);
#pragma warning restore CS0618
        await Assert.That(options.StableWindowCount).IsEqualTo(3);
    }

    #endregion

    #region Custom stable window count

    [Test]
    public async Task EvaluateAndAdjust_CustomStableWindowOf5_RequiresFiveSignals()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            MinPartitionFetchBytes = 500_000,
            InitialPartitionFetchBytes = 1_000_000,
            StableWindowCount = 5,
            GrowthFactor = 1.5
        };
        var sizer = new AdaptiveFetchSizer(options);

        // 4 signals should not trigger growth
        for (int i = 0; i < 4; i++)
        {
            sizer.EvaluateAndAdjust(0.3);
        }

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(1_000_000);

        // 5th signal triggers growth
        sizer.EvaluateAndAdjust(0.3);
        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(2 * 1024 * 1024);
    }

    #endregion

    #region Counters reset after adjustment

    [Test]
    public async Task EvaluateAndAdjust_CountersResetAfterGrow()
    {
        AdaptiveFetchSizer sizer = CreateSizerWithWindowOne();

        sizer.EvaluateAndAdjust(0.3); // Triggers grow, resets counter
        await Assert.That(sizer.ConsecutiveGrowSignals).IsEqualTo(0);
    }

    [Test]
    public async Task EvaluateAndAdjust_CountersResetAfterShrink()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 4_000_000,
            StableWindowCount = 1
        };
        var sizer = new AdaptiveFetchSizer(options);

        sizer.ReportMemoryPressure(); // Triggers shrink, resets counter
        await Assert.That(sizer.ConsecutiveShrinkSignals).IsEqualTo(0);
    }

    #endregion

    #region Input validation

    [Test]
    public async Task Constructor_ThrowsWhenMinPartitionFetchBytesExceedsInitial()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            MinPartitionFetchBytes = 2_000_000,
            InitialPartitionFetchBytes = 1_000_000
        };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_ThrowsWhenInitialPartitionFetchBytesExceedsMax()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialPartitionFetchBytes = 20_000_000,
            MaxPartitionFetchBytes = 16_000_000
        };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_ThrowsWhenMinFetchMaxBytesExceedsInitial()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            MinFetchMaxBytes = 60_000_000,
            InitialFetchMaxBytes = 50_000_000
        };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_ThrowsWhenInitialFetchMaxBytesExceedsMax()
    {
        var options = new AdaptiveFetchSizingOptions
        {
            InitialFetchMaxBytes = 200_000_000,
            MaxFetchMaxBytes = 100_000_000
        };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_ThrowsWhenGrowthFactorIsOne()
    {
        var options = new AdaptiveFetchSizingOptions { GrowthFactor = 1.0 };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_ThrowsWhenGrowthFactorIsLessThanOne()
    {
        var options = new AdaptiveFetchSizingOptions { GrowthFactor = 0.5 };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_ThrowsWhenShrinkFactorIsZero()
    {
        var options = new AdaptiveFetchSizingOptions { ShrinkFactor = 0.0 };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_ThrowsWhenShrinkFactorIsOne()
    {
        var options = new AdaptiveFetchSizingOptions { ShrinkFactor = 1.0 };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    [Test]
    [Arguments(2.0)]
    [Arguments(3.0)]
    public async Task GrowThreshold_AtOrAboveDefaultShrinkThreshold_IsUsed(double growThreshold)
    {
        var sizer = new AdaptiveFetchSizer(new AdaptiveFetchSizingOptions
        {
            GrowThreshold = growThreshold,
            StableWindowCount = 1
        });

        sizer.EvaluateAndAdjust(growThreshold);
        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(1024 * 1024);

        sizer.EvaluateAndAdjust(growThreshold - 0.1);
        await Assert.That(sizer.CurrentPartitionFetchBytes).IsEqualTo(2 * 1024 * 1024);
    }

    [Test]
    public async Task Constructor_ThrowsWhenStableWindowCountIsZero()
    {
        var options = new AdaptiveFetchSizingOptions { StableWindowCount = 0 };

        Func<AdaptiveFetchSizer> act = () => new AdaptiveFetchSizer(options);

        await Assert.That(act).Throws<ArgumentException>();
    }

    #endregion

    #region Helpers

    private static AdaptiveFetchSizer CreateSizer()
    {
        return new(new AdaptiveFetchSizingOptions());
    }

    private static AdaptiveFetchSizer CreateSizerWithWindowOne()
    {
        return new(new AdaptiveFetchSizingOptions { StableWindowCount = 1 });
    }

    #endregion
}
