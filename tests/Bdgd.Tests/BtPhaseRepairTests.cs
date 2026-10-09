using Bdgd.OpenDss;

using Xunit;

using static Bdgd.OpenDss.BtPhaseRepair;

namespace Bdgd.Tests;

// The three registry errors found in the Copel BDGD (2025), on a transformer T with a 3-phase + neutral secondary.
public class BtPhaseRepairTests
{
    private static readonly (string, string)[] Transformer = [("T", "1.2.3.4")];

    [Fact]
    public void Consistent_network_is_unchanged()
    {
        var fix = Compute(Transformer,
            [new Line("SBT_1", "T", "A", "1.2.3.4", 4), new Line("RBT_1", "A", "UC", "1.4", 2)],
            [new Load("BT_1", "UC", "1.4", "1", "Wye")]);
        Assert.Empty(fix.LineNodes);
        Assert.Empty(fix.Loads);
    }

    [Fact]
    public void Drop_on_a_phase_the_segment_lacks_moves_to_an_available_phase()
    {
        // Segment AB+N, drop and consumer on phase C
        var fix = Compute(Transformer,
            [new Line("SBT_1", "T", "A", "1.2.4", 3), new Line("RBT_1", "A", "UC", "3.4", 2)],
            [new Load("BT_1", "UC", "3.4", "1", "Wye")]);
        Assert.Equal("1.4", fix.LineNodes["RBT_1"]);
        Assert.Equal(new LoadFix("1.4", "1", "Wye"), fix.Loads["BT_1"]);
    }

    [Fact]
    public void Three_phase_consumer_on_a_two_phase_segment_becomes_phase_to_phase()
    {
        var fix = Compute(Transformer,
            [new Line("SBT_1", "T", "A", "1.2.4", 3), new Line("RBT_1", "A", "UC", "1.2.3.4", 4)],
            [new Load("BT_1", "UC", "1.2.3.4", "3", "Delta")]);
        Assert.Equal("1.2.4", fix.LineNodes["RBT_1"]);
        Assert.Equal(new LoadFix("1.2", "1", "Delta"), fix.Loads["BT_1"]);
    }

    [Fact]
    public void Drop_without_neutral_gets_it_for_a_phase_to_neutral_consumer()
    {
        // Mux/Copel case: drop AB (no neutral), consumer A-N: node 4 would float and zero the whole feeder
        var fix = Compute(Transformer,
            [new Line("RBT_1", "T", "UC", "1.2", 2)],
            [new Load("BT_1", "UC", "1.4", "1", "Wye")]);
        Assert.Equal("1.2.4", fix.LineNodes["RBT_1"]);
        Assert.Empty(fix.Loads);
    }

    [Fact]
    public void Neutral_only_segment_carries_the_phases_used_downstream()
    {
        var fix = Compute(Transformer,
            [new Line("SBT_1", "T", "A", "4", 1), new Line("RBT_1", "A", "UC", "1.2.3.4", 4)],
            [new Load("BT_1", "UC", "1.2.3.4", "3", "Delta")]);
        Assert.Equal("1.2.3.4", fix.LineNodes["SBT_1"]);
        Assert.Empty(fix.Loads);
    }
}
