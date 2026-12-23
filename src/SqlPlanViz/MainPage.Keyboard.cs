using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SqlPlanViz.Common;
using SqlPlanViz.Controls;
using SqlPlanViz.Model;
using SqlPlanViz.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace SqlPlanViz;

/// <summary>
/// The keyboard (Sagaro app standard §10): G-chords to views, J / K through the current list,
/// Alt+← / Alt+→ through the inspector's selections, and F6 / Shift+F6 between regions. Ctrl+K,
/// Ctrl+, and Ctrl+Enter are accelerators set up with the editor.
/// </summary>
public sealed partial class MainPage
{
#pragma warning disable SR5000 // This is where KeyChord gets its real clock; tests pass their own.
    private readonly KeyChord _chord = new(() => DateTime.UtcNow);
#pragma warning restore SR5000
    private readonly SelectionHistory<PlanNode> _selectionHistory = new();
    private readonly Dictionary<int, WeakReference<DependencyObject>> _regionFocus = [];
    private bool _restoringSelection;

    private void SetUpKeyboard()
    {
        // Tunnelling, so a chord's second key never also acts on the canvas (G F is Fix, not fit).
        PreviewKeyDown += OnPagePreviewKeyDown;

        foreach ((VirtualKey key, int direction) in new[] { (VirtualKey.Left, -1), (VirtualKey.Right, 1) })
        {
            KeyboardAccelerator accelerator = new() { Key = key, Modifiers = VirtualKeyModifiers.Menu };
            accelerator.Invoked += (_, args) =>
            {
                args.Handled = true;
                StepSelectionHistory(direction);
            };
            KeyboardAccelerators.Add(accelerator);
        }

        // The mouse's back and forward buttons do the same.
        PointerPressed += (_, e) =>
        {
            PointerPointProperties properties = e.GetCurrentPoint(this).Properties;
            if (properties.IsXButton1Pressed || properties.IsXButton2Pressed)
            {
                e.Handled = true;
                StepSelectionHistory(properties.IsXButton1Pressed ? -1 : 1);
            }
        };

        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.SelectedNode) && !_restoringSelection && ViewModel.SelectedNode is { } node)
            {
                _selectionHistory.Push(node);
            }
        };
        ViewModel.PlanLoaded += (_, _) => _selectionHistory.Clear();

        // Each F6 region remembers where focus last was.
        GotFocus += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && RegionOf(source) is int region)
            {
                _regionFocus[region] = new WeakReference<DependencyObject>(source);
            }
        };
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>Text fields and the SQL editor keep their letters (and G-chords never start there).</summary>
    private bool FocusIsInTextInput()
    {
        for (DependencyObject? element = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
             element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            switch (element)
            {
                case TextBox or PasswordBox or AutoSuggestBox or NumberBox or RichEditBox or SqlEditorControl:
                case ComboBox { IsDropDownOpen: true }:
                    return true;
            }
        }

        return false;
    }

    private void OnPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F6)
        {
            e.Handled = true;
            MoveRegion(IsDown(VirtualKey.Shift) ? -1 : 1);
            return;
        }

        if (Palette.IsOpen || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu) || IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows))
        {
            _chord.Reset();
            return;
        }

        if (e.Key is < VirtualKey.A or > VirtualKey.Z || FocusIsInTextInput())
        {
            if (e.Key is not (VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift))
            {
                _chord.Reset();
            }

            return;
        }

        char letter = (char)('A' + (e.Key - VirtualKey.A));
        if (_chord.Press(letter, out bool consumed) is char view)
        {
            GoToChord(view);
        }

        if (consumed)
        {
            e.Handled = true;
            return;
        }

        if (letter is 'J' or 'K')
        {
            e.Handled = true;
            StepList(letter == 'J' ? 1 : -1);
        }
    }

    /// <summary>G F, G P, G R, G Q, G A, G C, G S. A view that can't open ignores its chord.</summary>
    private void GoToChord(char letter)
    {
        switch (letter)
        {
            case 'F': SetViewMode(ViewMode.Fix); break;
            case 'P': SetFlameMode(false); break;
            case 'R': SetViewMode(ViewMode.Ranked); break;
            case 'Q': SetViewMode(ViewMode.History); break;
            case 'A': SetViewMode(ViewMode.Library); break;
            case 'C' when ViewModel.HasDiff: SetViewMode(ViewMode.Compare); break;
            case 'S': OpenSettings(); break;
        }
    }

    /// <summary>J / K: next or previous record in the current view's list; the inspector follows.</summary>
    private void StepList(int direction)
    {
        switch (ViewModel.ViewMode)
        {
            case ViewMode.Tree:
                Canvas.StepFinding(direction);
                break;
            case ViewMode.Fix:
                StepFinding(direction);
                break;
            case ViewMode.Ranked:
                StepNode(ViewModel.RankedOperators.Select(item => (PlanNode?)item.Node).ToList(), direction);
                break;
            case ViewMode.Compare:
                StepNode(ViewModel.DiffDeltas.Select(item => item.TargetNode).ToList(), direction);
                break;
            case ViewMode.History:
                StepFocus(QueryStoreList, direction);
                break;
        }
    }

    private void StepFinding(int direction)
    {
        ObservableCollection<FindingItem> findings = ViewModel.Findings;
        if (findings.Count == 0)
        {
            return;
        }

        int index = ViewModel.SelectedFinding is { } current ? findings.IndexOf(current) : -1;
        FindingItem next = findings[Math.Clamp(index + direction, 0, findings.Count - 1)];
        ViewModel.SelectedFinding = next;
        if (next.PrimaryNode is { } node)
        {
            ViewModel.SelectedNode = node;
        }
    }

    private void StepNode(IReadOnlyList<PlanNode?> nodes, int direction)
    {
        List<PlanNode?> candidates = nodes.Where(n => n is not null).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        int index = ViewModel.SelectedNode is { } current ? candidates.IndexOf(current) : -1;
        ViewModel.SelectedNode = candidates[Math.Clamp(index + direction, 0, candidates.Count - 1)];
    }

    /// <summary>Moves keyboard focus between a list's row buttons (lists with no selection of their own).</summary>
    private void StepFocus(DependencyObject list, int direction)
    {
        List<Control> rows = new();
        void Collect(DependencyObject element)
        {
            if (element is Button row)
            {
                rows.Add(row);
                return;
            }

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                Collect(VisualTreeHelper.GetChild(element, i));
            }
        }

        Collect(list);
        if (rows.Count == 0)
        {
            return;
        }

        object? focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot);
        int index = rows.FindIndex(r => ReferenceEquals(r, focused));
        rows[Math.Clamp(index + direction, 0, rows.Count - 1)].Focus(FocusState.Keyboard);
    }

    /// <summary>Alt+← / Alt+→: re-selects an earlier operator, showing the plan if it isn't visible.</summary>
    private void StepSelectionHistory(int direction)
    {
        if ((direction < 0 ? _selectionHistory.Back() : _selectionHistory.Forward()) is not { } node)
        {
            return;
        }

        _restoringSelection = true;
        try
        {
            if (ViewModel.ViewMode is ViewMode.Settings or ViewMode.About or ViewMode.History or ViewMode.Library)
            {
                SetViewMode(ViewMode.Tree);
            }

            ViewModel.SelectedNode = node;
            if (ViewModel.ViewMode == ViewMode.Tree)
            {
                Canvas.BringIntoView(node);
            }
        }
        finally
        {
            _restoringSelection = false;
        }
    }

    // F6 regions, in order: rail, centre, inspector (or its sheet), editor.
    private UIElement[] Regions => [ViewRail, CentreRegion(), InspectorPane, EditorPane];

    private UIElement CentreRegion() => ViewModel.ViewMode is ViewMode.Settings or ViewMode.About ? FullViewHost : LeftContent;

    private int? RegionOf(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ViewRail))
            {
                return 0;
            }

            // The splitter between the centre and the editor belongs to neither region.
            if (ReferenceEquals(current, EditorSplitter))
            {
                return null;
            }

            if (ReferenceEquals(current, EditorPane))
            {
                return 3;
            }

            if (ReferenceEquals(current, InspectorPane))
            {
                return 2;
            }

            if (ReferenceEquals(current, LeftContent) || ReferenceEquals(current, FullViewHost))
            {
                return 1;
            }
        }

        return null;
    }

    private void MoveRegion(int direction)
    {
        UIElement[] regions = Regions;
        DependencyObject? focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        int current = focused is null ? -1 : RegionOf(focused) ?? -1;
        for (int step = 1; step <= regions.Length; step++)
        {
            int index = ((current + (direction * step)) % regions.Length + regions.Length) % regions.Length;
            if (index == 1 && !(CentreRegion().Visibility == Visibility.Visible))
            {
                continue;
            }

            if (regions[index].Visibility != Visibility.Visible)
            {
                continue;
            }

            if (FocusRegion(index))
            {
                return;
            }
        }
    }

    private bool FocusRegion(int index)
    {
        if (_regionFocus.TryGetValue(index, out WeakReference<DependencyObject>? remembered)
            && remembered.TryGetTarget(out DependencyObject? target)
            && target is Control { Visibility: Visibility.Visible, IsEnabled: true } rememberedControl
            && RegionOf(rememberedControl) == index
            && (index != 1 || IsInside(rememberedControl, CentrePane()))
            && rememberedControl.Focus(FocusState.Keyboard))
        {
            return true;
        }

        // The centre's default is the current view's canvas or list.
        Control? first = index switch
        {
            1 when ViewModel.ViewMode == ViewMode.Tree => _flameMode ? Flame : Canvas,
            3 => SqlEditor,
            _ => FirstFocusable(index == 1 ? CentrePane() : Regions[index]),
        };
        return first?.Focus(FocusState.Keyboard) ?? false;
    }

    private static bool IsInside(DependencyObject element, DependencyObject root)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, root))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The first visible, enabled tab stop inside <paramref name="root"/>, in tree order.</summary>
    private static Control? FirstFocusable(DependencyObject root)
    {
        if (root is UIElement { Visibility: not Visibility.Visible })
        {
            return null;
        }

        if (root is Control { IsTabStop: true, IsEnabled: true } control)
        {
            return control;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FirstFocusable(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private DependencyObject CentrePane() => ViewModel.ViewMode switch
    {
        ViewMode.Ranked => OperatorListPane,
        ViewMode.History => QueryStorePane,
        ViewMode.Library => AntiPatternPane,
        ViewMode.Fix => FixPane,
        ViewMode.Compare => ComparePane,
        ViewMode.Settings or ViewMode.About => FullViewHost,
        _ => _flameMode ? Flame : Canvas,
    };
}
