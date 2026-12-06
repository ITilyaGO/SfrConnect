namespace SfrConnect.Tests;

public partial class SfrCardMaintenanceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationMatchesPhoneAndPreservesAllPunchCells(bool sameNumber)
    {
        using var transport = new CardMemory();
        transport.Cells[4] = [127, 0, 0xF0, 0xA5];
        for (int i = 6; i <= 127; i++) transport.Cells[i] = [(byte)i, 0x12, 0x34, 0x56];
        var before = transport.Cells.Select(c => c.ToArray()).ToArray();
        using var station = new SfrStation(transport);
        var result = await new SfrNumberWriter(station).AssignAsync(sameNumber ? 2 : 123);
        Assert.True(result.Success);
        Assert.True(result.SignalSent);
        Assert.False(result.CardCleared);
        Assert.Equal(before[0], transport.Cells[0]);
        Assert.Equal(new byte[4], transport.Cells[2]);
        Assert.Equal(new byte[] { sameNumber ? (byte)2 : (byte)123, 0, 0, 0 }, transport.Cells[3]);
        Assert.Equal(new byte[] { 5, 0, 0, 0 }, transport.Cells[4]);
        Assert.Equal(new byte[4], transport.Cells[5]);
        for (int i = 6; i <= 127; i++) Assert.Equal(before[i], transport.Cells[i]);
        Assert.DoesNotContain(transport.Requests, q => q[3] == 1 && q[4] >= 6);
    }

    [Theory]
    [InlineData(2, 0x55)]
    [InlineData(4, 0x55)]
    [InlineData(5, 0x55)]
    [InlineData(2, 8)]
    [InlineData(4, 8)]
    [InlineData(5, 8)]
    public async Task ServiceCellMustBeVerifiedBeforeContinuing(byte cell, byte reply)
    {
        using var transport = new CardMemory { IgnoreWriteCell = cell, WriteReplyCode = reply };
        using var station = new SfrStation(transport);
        var result = await new SfrNumberWriter(station).AssignAsync(123);
        Assert.False(result.Success);
        Assert.True(result.CardMayHaveChanged);
        Assert.Equal(SfrAssignmentFailure.WriteUnverified, result.Failure);
        Assert.Equal(cell, result.LastAttemptedCell);
        Assert.Equal(cell, transport.Mutations[^1][4]);
        Assert.DoesNotContain(transport.Requests, q => q[3] == 3);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task FinalPreparationCheckDetectsChangedServiceCell(byte cell)
    {
        using var transport = new CardMemory
        {
            OnRequest = (memory, q) =>
            {
                if (q[3] == 2 && q[4] == 1) memory.Cells[cell] = [6, 0, 0, 0];
            }
        };
        using var station = new SfrStation(transport);
        var result = await new SfrNumberWriter(station).AssignAsync(123);
        Assert.False(result.Success);
        Assert.True(result.CardMayHaveChanged);
        Assert.DoesNotContain(transport.Requests, q => q[3] == 3);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    public async Task ServiceCellReadbackWaitsForReturnWithoutRepeatingWrite(byte cell, bool returns)
    {
        var clock = new MaintenanceClock();
        using var transport = new CardMemory
        {
            OnRequest = (memory, q) => { if (q[3] == 2 && q[4] == cell) memory.Present = false; }
        };
        using var station = new SfrStation(transport, verificationClock: clock, verificationDelay: delay =>
        {
            clock.Advance(delay);
            if (returns && clock.Milliseconds >= 4200) transport.Present = true;
        });
        var result = await new SfrNumberWriter(station).AssignAsync(123);
        Assert.Equal(returns, result.Success);
        Assert.Equal(returns, result.SignalSent);
        Assert.All(transport.Mutations.GroupBy(q => q[4]), g => Assert.Single(g));
        if (!returns)
        {
            Assert.Equal(cell, result.LastAttemptedCell);
            Assert.Equal(cell, transport.Mutations[^1][4]);
        }
    }

    [Theory]
    [InlineData(SfrClearMode.AfterEachWrite, false)]
    [InlineData(SfrClearMode.FullMemory, false)]
    [InlineData(SfrClearMode.ThroughLastNonEmptyCell, false)]
    [InlineData(SfrClearMode.AfterEachWrite, true)]
    [InlineData(SfrClearMode.FullMemory, true)]
    [InlineData(SfrClearMode.ThroughLastNonEmptyCell, true)]
    public async Task ClearErasesSparseTailBeforeHeadAndCommitsHeaderLast(SfrClearMode mode, bool service)
    {
        using var transport = new CardMemory();
        if (service) transport.Cells[4] = [0, 1, 0, 0];
        transport.Cells[35] = [31, 1, 2, 3];
        transport.Cells[90] = [32, 1, 2, 3];
        transport.Cells[127] = [33, 1, 2, 3];
        using var station = new SfrStation(transport, options: new SfrStationOptions { ClearMode = mode });
        var result = await new SfrNumberWriter(station).AssignAsync(123, clearCard: true);
        Assert.True(result.Success);
        Assert.Equal(new byte[] { 127, 90, 35, 6, 5, 2, 3, 4, 1 }, transport.Mutations.Select(q => q[4]));
        Assert.All(transport.Cells.Skip(5), c => Assert.Equal(new byte[4], c));
    }

    [Theory]
    [InlineData(127)]
    [InlineData(70)]
    [InlineData(6)]
    public async Task InterruptedDescendingClearLeavesContiguousPrefixAndCanBeRetried(byte interruptedCell)
    {
        bool interrupt = true;
        using var transport = new CardMemory
        {
            OnRequest = (_, q) =>
            {
                if (interrupt && q[3] == 2 && q[4] == interruptedCell)
                    throw new IOException("Card removed before write.");
            }
        };
        for (int i = 5; i <= 127; i++) transport.Cells[i] = [31, 1, 2, 3];
        transport.Cells[4] = [127, 0, 0xF0, 0];
        using var station = new SfrStation(transport);
        var result = await new SfrNumberWriter(station).AssignAsync(123, clearCard: true);
        Assert.False(result.Success);
        Assert.Equal(interruptedCell, result.LastAttemptedCell);
        Assert.DoesNotContain(transport.Requests, q => q[3] == 3);
        for (int i = 5; i <= interruptedCell; i++) Assert.Equal((byte)31, transport.Cells[i][0]);
        for (int i = interruptedCell + 1; i <= 127; i++) Assert.Equal(new byte[4], transport.Cells[i]);
        Assert.Equal(new byte[] { 127, 0, 0xF0, 0 }, transport.Cells[4]);
        interrupt = false;
        using var reopened = new SfrStation(transport);
        var retry = await new SfrNumberWriter(reopened).AssignAsync(123, clearCard: true);
        Assert.True(retry.Success);
        Assert.All(transport.Cells.Skip(5), c => Assert.Equal(new byte[4], c));
    }
}
