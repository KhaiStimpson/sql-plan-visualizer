using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SqlPlanViz.Editing;
using SqlPlanViz.ViewModels;

namespace SqlPlanViz.Views;

/// <summary>
/// The parameters strip under the editor (live-plan-editor-plan.md Phase 3).
///
/// A view over <see cref="SqlEditorViewModel"/>, which owns the bindings — the composer needs
/// them at capture time and the view model is what decides when the batch is sendable, so the
/// strip holding its own copy would be a second source of truth.
///
/// Scalars are templated in XAML; table-valued parameters are built here, because their shape
/// is not known until a table type is chosen and there is no fixed template to write for a
/// grid whose columns arrive at runtime.
/// </summary>
public sealed partial class ParameterStrip : UserControl
{
    /// <summary>The cards in <c>TableHost</c>, in order. Kept so a change updates them in place.</summary>
    private readonly List<TableCard> _tableCards = [];

    private SqlEditorViewModel? _viewModel;

    public ParameterStrip()
    {
        InitializeComponent();

        // The table grid is built in code from GaugeTokens, so it is rebuilt with the theme.
        ActualThemeChanged += (_, _) => RebuildTables();
    }

    /// <summary>Raised when a row is added or removed, so the host can recompose and mark stale.</summary>
    public event EventHandler? BindingsChanged;

    public void Bind(SqlEditorViewModel viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.ParametersChanged -= OnParametersChanged;
        }

        _viewModel = viewModel;
        _viewModel.ParametersChanged += OnParametersChanged;
        ItemsHost.ItemsSource = viewModel.ScalarParameters;
        Refresh();
    }

    /// <summary>Fills a table-valued parameter's grid shape. Phase 6 feeds this from sys.table_types.</summary>
    public void SetTableTypeColumns(string parameterName, string tableTypeName, IEnumerable<TvpColumn> columns)
    {
        ParameterBindingItem? item = _viewModel?.Parameters.FirstOrDefault(p =>
            string.Equals(p.Name, parameterName, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return;
        }

        // This is also called after each keystroke in a cell, when the shape is the same as before
        // and rebuilding the grid would take the focus out of that cell.
        item.TableTypeName = tableTypeName;
        if (item.SetTableColumns(columns))
        {
            ShowGrid(item);
        }
    }

    private void OnParametersChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        ObservableCollection<ParameterBindingItem>? parameters = _viewModel?.Parameters;
        int count = parameters?.Count ?? 0;

        HeaderText.Text = "Parameters";
        CountText.Text = count == 0 ? string.Empty : count.ToString(System.Globalization.CultureInfo.CurrentCulture);

        int invalid = parameters?.Count(p => !p.IsValid) ?? 0;
        HintText.Text = count == 0
            ? "This batch needs none."
            : invalid > 0
                ? $"{invalid} need{(invalid == 1 ? "s" : string.Empty)} a valid value before the batch can be sent."
                : "Values are written into a DECLARE prelude at capture time.";

        ResetButton.IsEnabled = parameters?.Any(p => p.PlanCompiledValue is not null || p.PlanRuntimeValue is not null) == true;

        // Collapse to nothing when there is nothing to show, per the plan: an unparameterised
        // query should cost no vertical space in a pane already competing with the plan for it.
        Root.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyExpanded();

        // This runs on every keystroke in a table's type box, so the cards are only rebuilt for a
        // different set of parameters: rebuilding one replaces the box being typed in.
        IEnumerable<ParameterBindingItem> tables = parameters?.Where(p => p.IsTableValued) ?? [];
        if (tables.SequenceEqual(_tableCards.Select(c => c.Parameter)))
        {
            _tableCards.ForEach(ShowMessage);
        }
        else
        {
            RebuildTables();
        }
    }

    private void ApplyExpanded()
    {
        bool expanded = ExpandToggle.IsChecked == true;
        ItemsHost.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ColumnHeadings.Visibility = expanded && _viewModel?.Parameters.Any(p => !p.IsTableValued) == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        TableHost.Visibility = expanded && TableHost.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // ChevronDown / ChevronRight in Segoe Fluent Icons.
        ExpandGlyph.Glyph = expanded ? "\uE70D" : "\uE76C";
    }

    private void OnToggleExpanded(object sender, RoutedEventArgs e) => ApplyExpanded();

    private void OnDataTypeGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is AutoSuggestBox { ItemsSource: null } box)
        {
            box.ItemsSource = ParameterTypeCatalog.CommonTypes;
        }
    }

    private void OnDataTypeTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        string text = sender.Text;
        sender.ItemsSource = string.IsNullOrEmpty(text)
            ? ParameterTypeCatalog.CommonTypes
            : ParameterTypeCatalog.CommonTypes.Where(t => t.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void OnDataTypeSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string text)
        {
            sender.Text = text;
        }
    }

    private void OnResetAll(object sender, RoutedEventArgs e)
    {
        _viewModel?.ResetParametersToPlanValues();
        BindingsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- Table-valued parameter grids --------------------------------------

    private void RebuildTables()
    {
        TableHost.Children.Clear();
        _tableCards.Clear();

        foreach (ParameterBindingItem? parameter in _viewModel?.Parameters.Where(p => p.IsTableValued) ?? [])
        {
            TableCard card = BuildTableCard(parameter);
            _tableCards.Add(card);
            TableHost.Children.Add(card.Root);
        }

        TableHost.Visibility = ExpandToggle.IsChecked == true && TableHost.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Gauge colours for the code-built table grid, in this control's theme.</summary>
    private Themes.GaugeTokenSet Tokens => Themes.GaugeTokens.For(ActualTheme);

    /// <summary>One table-valued parameter's card, and the two parts of it that change after it is built.</summary>
    private sealed record TableCard(ParameterBindingItem Parameter, Border Root, Border GridHost, TextBlock Message);

    /// <summary>Redraws a parameter's rows and columns, leaving its type box alone.</summary>
    private void ShowGrid(ParameterBindingItem parameter)
    {
        if (_tableCards.Find(c => c.Parameter == parameter) is { } card)
        {
            ShowGrid(card);
        }
    }

    private void ShowGrid(TableCard card)
    {
        bool hasColumns = card.Parameter.Columns.Count > 0;
        card.GridHost.Child = hasColumns ? BuildGrid(card.Parameter) : null;
        card.GridHost.Visibility = hasColumns ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void ShowMessage(TableCard card)
    {
        card.Message.Text = card.Parameter.ValidationMessage ?? string.Empty;
        card.Message.Visibility = card.Parameter.IsValid ? Visibility.Collapsed : Visibility.Visible;
    }

    private TableCard BuildTableCard(ParameterBindingItem parameter)
    {
        StackPanel panel = new() { Spacing = 6 };

        Grid header = new() { ColumnSpacing = 10, Padding = new Thickness(10, 6, 10, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        TextBlock name = new()
        {
            Text = parameter.Name,
            FontFamily = Themes.GaugeFonts.Mono,
            FontSize = 12,
            Foreground = new SolidColorBrush(Tokens.Code),
            VerticalAlignment = VerticalAlignment.Center,
        };

        TextBox typeBox = new()
        {
            Text = parameter.TableTypeName,
            FontSize = 12,
            PlaceholderText = "table type, e.g. dbo.IdList",
            IsSpellCheckEnabled = false,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(typeBox, parameter.TypeFieldName);
        typeBox.TextChanged += (_, _) => parameter.TableTypeName = typeBox.Text;

        Button addRow = new() { Content = "Add row", FontSize = 12.5, Style = (Style)Application.Current.Resources["GaugeGhostButton"] };
        addRow.Click += (_, _) =>
        {
            if (parameter.Columns.Count == 0)
            {
                // With no known shape there is nothing to add a row to; one text column keeps
                // the common case — a list of ids — usable with no catalog connected.
                parameter.SetTableColumns([new TvpColumn { Name = "Value", DataType = "nvarchar(100)" }]);
            }

            parameter.AddRow();
            ShowGrid(parameter);
            BindingsChanged?.Invoke(this, EventArgs.Empty);
        };

        Grid.SetColumn(typeBox, 1);
        Grid.SetColumn(addRow, 2);
        header.Children.Add(name);
        header.Children.Add(typeBox);
        header.Children.Add(addRow);
        panel.Children.Add(header);

        Border gridHost = new();
        TextBlock message = new() { FontSize = 12, Foreground = new SolidColorBrush(Tokens.Crit) };
        panel.Children.Add(gridHost);
        panel.Children.Add(message);

        // The GaugeTable treatment: a line-bordered block, no tinted card fill.
        Border root = new()
        {
            Child = panel,
            Padding = new Thickness(0, 0, 0, 8),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Tokens.Line),
        };

        TableCard card = new(parameter, root, gridHost, message);
        ShowGrid(card);
        ShowMessage(card);
        return card;
    }

    private Grid BuildGrid(ParameterBindingItem parameter)
    {
        Grid grid = new() { ColumnSpacing = 6, RowSpacing = 4, Padding = new Thickness(10, 0, 10, 0) };

        foreach (TvpColumnItem _ in parameter.Columns)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int c = 0; c < parameter.Columns.Count; c++)
        {
            TextBlock heading = new()
            {
                Text = $"{parameter.Columns[c].Name} · {parameter.Columns[c].DataType}",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                Foreground = new SolidColorBrush(Tokens.Fg2),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(heading, c);
            grid.Children.Add(heading);
        }

        for (int r = 0; r < parameter.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            TvpRowItem row = parameter.Rows[r];

            for (int c = 0; c < parameter.Columns.Count && c < row.Cells.Count; c++)
            {
                TvpCellItem cell = row.Cells[c];
                TextBox box = new()
                {
                    Text = cell.Value,
                    FontFamily = Themes.GaugeFonts.Mono,
                    FontSize = 12,
                    IsSpellCheckEnabled = false,
                    PlaceholderText = cell.IsNull ? "NULL" : string.Empty,
                    IsEnabled = !cell.IsNull,
                };
                box.TextChanged += (_, _) =>
                {
                    cell.Value = box.Text;
                    BindingsChanged?.Invoke(this, EventArgs.Empty);
                };

                // The per-cell NULL toggle: the same explicit distinction the scalar rows
                // make, one level down, because an empty cell is an empty string.
                ToggleButton nullToggle = new()
                {
                    Content = "∅",
                    FontSize = 10,
                    MinWidth = 0,
                    Padding = new Thickness(5, 0, 5, 0),
                    IsChecked = cell.IsNull,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ToolTipService.SetToolTip(nullToggle, "Bind this cell to NULL");
                nullToggle.Click += (_, _) =>
                {
                    cell.IsNull = nullToggle.IsChecked == true;
                    box.IsEnabled = !cell.IsNull;
                    box.PlaceholderText = cell.IsNull ? "NULL" : string.Empty;
                    BindingsChanged?.Invoke(this, EventArgs.Empty);
                };

                Grid cellPanel = new() { ColumnSpacing = 4 };
                cellPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                cellPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(nullToggle, 1);
                cellPanel.Children.Add(box);
                cellPanel.Children.Add(nullToggle);

                Grid.SetColumn(cellPanel, c);
                Grid.SetRow(cellPanel, r + 1);
                grid.Children.Add(cellPanel);
            }

            Button remove = new()
            {
                Content = new FontIcon { Glyph = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 11 },
                Style = (Style)Application.Current.Resources["GaugeIconButton"],
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, "Remove row");
            TvpRowItem captured = row;
            remove.Click += (_, _) =>
            {
                parameter.RemoveRow(captured);
                ShowGrid(parameter);
                BindingsChanged?.Invoke(this, EventArgs.Empty);
            };

            Grid.SetColumn(remove, parameter.Columns.Count);
            Grid.SetRow(remove, r + 1);
            grid.Children.Add(remove);
        }

        return grid;
    }
}
