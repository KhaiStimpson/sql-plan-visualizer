using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace SqlPlanViz.Controls;

/// <summary>
/// The inspector splitter (Sagaro app standard §3): a 1px line drawn in a 5px hit area with the
/// SizeWestEast cursor. Dragging, or Left/Right in 24px steps, resizes the column to its right;
/// double-click resets it. The host clamps the width and saves it. The line itself is the
/// content, set in XAML so it takes theme and high-contrast brushes from resources.
/// </summary>
public sealed partial class ColumnSplitter : ContentControl
{
    private const double KeyStep = 24;

    private bool _dragging;
    private double _dragStartX;
    private double _dragStartWidth;

    public ColumnSplitter()
    {
        Width = 5;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;


        PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => EndDrag();
        DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            ResetRequested?.Invoke(this, EventArgs.Empty);
        };
        KeyDown += OnKeyDown;

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "Resize the inspector");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(this, "InspectorSplitter");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(this, "Left and Right resize; double-click resets to 360 pixels.");
    }

    /// <summary>The column this splitter resizes: the one to its right.</summary>
    public ColumnDefinition? TargetColumn { get; set; }

    /// <summary>Asked for a new width; the host clamps and applies it.</summary>
    public event EventHandler<double>? WidthRequested;

    /// <summary>A drag or key step finished: the host saves the width.</summary>
    public event EventHandler? ResizeCompleted;

    /// <summary>Double-click: back to the default width.</summary>
    public event EventHandler? ResetRequested;

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (TargetColumn is null)
        {
            return;
        }

        _dragging = true;
        _dragStartX = e.GetCurrentPoint(null).Position.X;
        _dragStartWidth = TargetColumn.ActualWidth;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        // The column is to the right, so dragging left grows it.
        WidthRequested?.Invoke(this, _dragStartWidth + (_dragStartX - e.GetCurrentPoint(null).Position.X));
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        ReleasePointerCapture(e.Pointer);
        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ResizeCompleted?.Invoke(this, EventArgs.Empty);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (TargetColumn is null || e.Key is not (VirtualKey.Left or VirtualKey.Right))
        {
            return;
        }

        WidthRequested?.Invoke(this, TargetColumn.ActualWidth + (e.Key == VirtualKey.Left ? KeyStep : -KeyStep));
        ResizeCompleted?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }
}
