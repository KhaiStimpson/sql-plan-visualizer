using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;

namespace SqlPlanViz.Tests;

public class ProjectReferenceSmokeTests
{
    [Theory]
    [InlineData(SampleLoader.OrdersActual)]
    [InlineData(SampleLoader.NestedLoopLookupStorm)]
    [InlineData(SampleLoader.OrdersEstimated)]
    public void SampleLoaderLoadsAndParsesEmbeddedFixture(string sampleFileName)
    {
        string xml = SampleLoader.Load(sampleFileName);
        ExecutionPlan plan = ShowplanParser.Parse(xml, sampleFileName);

        Assert.NotEmpty(plan.Statements);
    }

    [Fact]
    public void EstimatedOnlyFixtureHasNoRuntimeStats()
    {
        string xml = SampleLoader.Load(SampleLoader.OrdersEstimated);
        ExecutionPlan plan = ShowplanParser.Parse(xml, SampleLoader.OrdersEstimated);

        Assert.False(plan.HasRuntimeStats);
        Assert.All(plan.Statements[0].AllNodes, node => Assert.Null(node.ActualRows));
    }
}
