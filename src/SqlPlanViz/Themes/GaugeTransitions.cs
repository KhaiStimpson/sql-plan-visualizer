using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SqlPlanViz.Themes;

/// <summary>
/// The Gauge <c>state</c> motion role on control templates (COMPONENTS.md "Motion"): hover,
/// pressed and selected colour changes fade over motion-fast. Set from a template as
/// <c>themes:GaugeTransitions.Background="True"</c> (a brush change on a Grid, Border or
/// ContentPresenter) or <c>.Opacity="True"</c> (a hover or current layer fading in). Under
/// reduced motion the transitions are removed, so the change is instant.
/// </summary>
public static class GaugeTransitions
{
    public static readonly DependencyProperty BackgroundProperty = DependencyProperty.RegisterAttached(
        "Background", typeof(bool), typeof(GaugeTransitions), new PropertyMetadata(false, OnChanged));

    public static readonly DependencyProperty OpacityProperty = DependencyProperty.RegisterAttached(
        "Opacity", typeof(bool), typeof(GaugeTransitions), new PropertyMetadata(false, OnChanged));

    private static readonly List<WeakReference<UIElement>> Tracked = [];

    static GaugeTransitions()
    {
        GaugeMotion.ReducedChanged += (_, _) =>
        {
            Tracked.RemoveAll(reference => !reference.TryGetTarget(out _));
            foreach (WeakReference<UIElement> reference in Tracked)
            {
                if (reference.TryGetTarget(out UIElement? element))
                {
                    Apply(element);
                }
            }
        };
    }

    public static bool GetBackground(DependencyObject element) => (bool)element.GetValue(BackgroundProperty);

    public static void SetBackground(DependencyObject element, bool value) => element.SetValue(BackgroundProperty, value);

    public static bool GetOpacity(DependencyObject element) => (bool)element.GetValue(OpacityProperty);

    public static void SetOpacity(DependencyObject element, bool value) => element.SetValue(OpacityProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UIElement element)
        {
            Tracked.Add(new WeakReference<UIElement>(element));
            Apply(element);
        }
    }

    private static void Apply(UIElement element)
    {
        bool reduced = GaugeMotion.Reduced;
        if (GetBackground(element))
        {
            BrushTransition? transition = reduced ? null : new Microsoft.UI.Xaml.BrushTransition { Duration = GaugeMotion.Fast };
            switch (element)
            {
                case Panel panel:
                    panel.BackgroundTransition = transition;
                    break;
                case Border border:
                    border.BackgroundTransition = transition;
                    break;
                case ContentPresenter presenter:
                    presenter.BackgroundTransition = transition;
                    break;
            }
        }

        if (GetOpacity(element))
        {
            element.OpacityTransition = reduced ? null : new ScalarTransition { Duration = GaugeMotion.Fast };
        }
    }
}
