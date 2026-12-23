using SqlPlanViz.Layout;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>
/// Guards the Phase 1 node-height increase (hot-path-plan.md): depth spacing must scale with
/// NodeHeight so a taller card never overlaps the row below it, and every node in a layout
/// must get the same height (the engine has no per-node variance).
/// </summary>
public class PlanLayoutEngineTests
{
    [Theory]
    [InlineData(SampleLoader.OrdersActual)]
    [InlineData(SampleLoader.NestedLoopLookupStorm)]
    public void AllNodesShareTheConfiguredHeight(string sampleFileName)
    {
        ExecutionPlan plan = ShowplanParser.Parse(SampleLoader.Load(sampleFileName), sampleFileName);
        PlanLayoutEngine engine = new();
        PlanLayout layout = engine.Layout(plan.Statements[0].Root);

        Assert.All(layout.Nodes, n => Assert.Equal(engine.NodeHeight, n.Height));
    }

    [Fact]
    public void DepthSpacingNeverLetsCardsOverlap()
    {
        ExecutionPlan plan = ShowplanParser.Parse(SampleLoader.Load(SampleLoader.OrdersActual));
        PlanLayoutEngine engine = new();
        PlanLayout layout = engine.Layout(plan.Statements[0].Root);

        List<IGrouping<int, NodeLayout>> byDepth = layout.Nodes.GroupBy(n => n.Depth).OrderBy(g => g.Key).ToList();
        for (int i = 1; i < byDepth.Count; i++)
        {
            double shallowerBottom = byDepth[i - 1].Max(n => n.Y) + engine.NodeHeight;
            double deeperTop = byDepth[i].Min(n => n.Y);
            Assert.True(
                deeperTop >= shallowerBottom,
                $"Depth {byDepth[i].Key} starts at {deeperTop} but depth {byDepth[i - 1].Key} cards extend to {shallowerBottom}.");
        }
    }
}
