using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SqlPlanViz.Model;
using SqlPlanViz.ViewModels;

namespace SqlPlanViz;

/// <summary>
/// Entity links (Sagaro app standard §7): a context menu with their secondary actions on right
/// click, Shift+F10 and the Menu key, and "current" reported to UI Automation (the closest
/// equivalent of aria-current) on links to the selected operator.
/// </summary>
public sealed partial class MainPage
{
    private void SetUpEntityLinks()
    {
        // ContextRequested bubbles and covers the mouse, Shift+F10 and the Menu key.
        ContextRequested += OnEntityContextRequested;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.SelectedNode))
            {
                DispatcherQueue.TryEnqueue(MarkCurrentEntityLinks);
            }
        };
    }

    /// <summary>The operator an entity link points at, from its Tag.</summary>
    private static PlanNode? EntityNode(object? tag) => tag switch
    {
        PlanNode node => node,
        FindingItem finding => finding.PrimaryNode,
        _ => tag?.GetType().GetProperty("Node")?.GetValue(tag) as PlanNode,
    };

    private static HyperlinkButton? EntityLinkFrom(DependencyObject? source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is HyperlinkButton link && EntityNode(link.Tag) is not null)
            {
                return link;
            }
        }

        return null;
    }

    private void OnEntityContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (EntityLinkFrom(e.OriginalSource as DependencyObject) is not { } link || EntityNode(link.Tag) is not { } node)
        {
            return;
        }

        e.Handled = true;
        var menu = new MenuFlyout { AreOpenCloseAnimationsEnabled = !Themes.GaugeMotion.Reduced };
        var show = new MenuFlyoutItem { Text = "Show in plan" };
        show.Click += (_, _) => ShowNodeInPlan(node);
        menu.Items.Add(show);

        var copyName = new MenuFlyoutItem { Text = "Copy name" };
        copyName.Click += (_, _) => CopyText(node.PhysicalOp);
        menu.Items.Add(copyName);

        if (!string.IsNullOrWhiteSpace(node.ObjectName))
        {
            var copyObject = new MenuFlyoutItem { Text = "Copy object name" };
            copyObject.Click += (_, _) => CopyText(node.ObjectName!);
            menu.Items.Add(copyObject);
        }

        if (e.TryGetPosition(link, out var point))
        {
            menu.ShowAt(link, new FlyoutShowOptions { Position = point });
        }
        else
        {
            menu.ShowAt(link);
        }
    }

    /// <summary>Menus keep the system reveal animation, off under reduced motion.</summary>
    private void OnMenuOpening(object? sender, object e)
    {
        if (sender is FlyoutBase flyout)
        {
            flyout.AreOpenCloseAnimationsEnabled = !Themes.GaugeMotion.Reduced;
        }
    }

    /// <summary>Links to the selected operator report ItemStatus "current"; the rest report nothing.</summary>
    private void MarkCurrentEntityLinks()
    {
        var selected = ViewModel.SelectedNode;
        foreach (var root in new UIElement[] { InspectorPane, FixPane, EditorPane })
        {
            Visit(root);
        }

        void Visit(DependencyObject element)
        {
            if (element is HyperlinkButton link && EntityNode(link.Tag) is { } node)
            {
                AutomationProperties.SetItemStatus(link, selected is not null && ReferenceEquals(node, selected) ? "current" : string.Empty);
            }

            var count = VisualTreeHelper.GetChildrenCount(element);
            for (var i = 0; i < count; i++)
            {
                Visit(VisualTreeHelper.GetChild(element, i));
            }
        }
    }
}
