namespace SqlPlanViz.ViewModels;

/// <summary>What the centre pane shows; the left rail's items (docs/gauge-design-system-plan.md Phase 3).</summary>
public enum ViewMode
{
    /// <summary>The plan canvas (or the flame view, which is a canvas mode within it).</summary>
    Tree,

    /// <summary>Operators ranked by self time (or by cost-model divergence).</summary>
    Ranked,

    /// <summary>Query Store plan history for the connected database.</summary>
    History,

    /// <summary>The named anti-pattern library.</summary>
    Library,

    /// <summary>
    /// The fix-first view: the verdict and the proposed changes as diffs against the user's
    /// SQL. First in the rail, and where a plan with findings opens.
    /// </summary>
    Fix,

    /// <summary>The per-operator delta between the two plans being compared.</summary>
    Compare,

    /// <summary>Settings: replaces the centre and the inspector (Sagaro app standard §5).</summary>
    Settings,

    /// <summary>About Sagaro PlanLens, reached from Settings and the palette.</summary>
    About,
}
