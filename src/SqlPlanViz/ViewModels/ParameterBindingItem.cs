using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SqlPlanViz.Editing;

namespace SqlPlanViz.ViewModels;

/// <summary>Which editor the parameter strip shows for a parameter's value.</summary>
public enum ParameterEditorKind
{
    Text,
    Numeric,
    DateTime,
    Guid,
    Bit,
    Binary,
    Table,
}

/// <summary>One row of a table-valued parameter's grid. Cells are text; typing happens per column.</summary>
public sealed partial class TvpRowItem : ObservableObject
{
    public ObservableCollection<TvpCellItem> Cells { get; } = [];
}

public sealed partial class TvpCellItem : ObservableObject
{
    [ObservableProperty]
    private string _value = string.Empty;

    [ObservableProperty]
    private bool _isNull;

    public string ColumnName { get; init; } = string.Empty;

    public string DataType { get; init; } = "nvarchar(100)";

    /// <summary>Null means NULL; the empty string means an empty string. The composer relies on it.</summary>
    public string? EffectiveValue => IsNull ? null : Value;
}

/// <summary>
/// One parameter in the strip under the editor (live-plan-editor-plan.md Phase 3).
///
/// Prefilled from the plan's own ParameterList where there is one, which is the whole point:
/// re-planning a parameterised query should not start with typing out its parameters, and the
/// values SQL Server compiled the plan for are the ones that reproduce it.
/// </summary>
public sealed partial class ParameterBindingItem : ObservableObject
{
    private readonly TimeProvider _timeProvider;

    // The two halves of a date and time value. Kept apart from Value because a half-typed time
    // can't be parsed back out of it, and the date must survive while the time is being typed.
    private DateOnly? _date;
    private string _timeText = string.Empty;
    private bool _composing;

    [ObservableProperty]
    private string _dataType = "nvarchar(100)";

    [ObservableProperty]
    private string _value = string.Empty;

    [ObservableProperty]
    private bool _isNull;

    [ObservableProperty]
    private string _tableTypeName = string.Empty;

    [ObservableProperty]
    private string? _validationMessage;

    /// <summary>Position within the parameter strip's scalar rows — drives the alternating row tint.</summary>
    [ObservableProperty]
    private int _rowIndex;

    public ParameterBindingItem(RequiredParameter parameter, TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
        Name = parameter.Name;
        DataType = parameter.DataType;
        TypeSource = parameter.TypeSource;
        IsTableValued = parameter.IsTableValued;
        PlanCompiledValue = parameter.PlanCompiledValue;
        PlanRuntimeValue = parameter.PlanRuntimeValue;

        if (IsTableValued)
        {
            TableTypeName = parameter.DataType;
        }

        // The runtime value is what the query really ran with; the compiled value is what the
        // optimizer chose the plan for. Prefer runtime, since that is the case being tuned —
        // and note when they differ, because that difference is parameter sniffing.
        string? prefill = parameter.PlanRuntimeValue ?? parameter.PlanCompiledValue;
        if (prefill is not null)
        {
            Value = prefill;
        }
        else if (parameter is { PlanCompiledValue: null, PlanRuntimeValue: null }
                 && HasPlanEntry(parameter))
        {
            IsNull = true;
        }

        Validate();
    }

    /// <summary>Accessible names for the strip's fields: "Type of @CustomerId".</summary>
    public string TypeFieldName => $"Type of {Name}";

    public string ValueFieldName => $"Value of {Name}";

    public string Name { get; }

    public ParameterTypeSource TypeSource { get; }

    public bool IsTableValued { get; }

    public string? PlanCompiledValue { get; }

    public string? PlanRuntimeValue { get; }

    public ObservableCollection<TvpColumnItem> Columns { get; } = [];

    public ObservableCollection<TvpRowItem> Rows { get; } = [];

    public bool IsValid => ValidationMessage is null;

    public bool IsScalar => !IsTableValued;

    /// <summary>Set when the plan's compiled and runtime values differ — the sniffing signal.</summary>
    public bool WasSniffed => PlanCompiledValue is not null
                              && PlanRuntimeValue is not null
                              && !string.Equals(PlanCompiledValue, PlanRuntimeValue, StringComparison.Ordinal);

    public string TypeSourceHint => TypeSource switch
    {
        ParameterTypeSource.Plan => "type from the plan",
        ParameterTypeSource.Inferred => "type inferred from the query — check it",
        _ => "type guessed — set it",
    };

    public ParameterEditorKind EditorKind
    {
        get
        {
            if (IsTableValued)
            {
                return ParameterEditorKind.Table;
            }

            if (SqlLiteral.IsBit(DataType))
            {
                return ParameterEditorKind.Bit;
            }

            if (SqlLiteral.IsNumeric(DataType))
            {
                return ParameterEditorKind.Numeric;
            }

            if (SqlLiteral.IsDateTime(DataType))
            {
                return ParameterEditorKind.DateTime;
            }

            if (SqlLiteral.IsGuid(DataType))
            {
                return ParameterEditorKind.Guid;
            }

            if (SqlLiteral.IsBinary(DataType))
            {
                return ParameterEditorKind.Binary;
            }

            return ParameterEditorKind.Text;
        }
    }

    /// <summary>
    /// The date half of a date and time value. Composed with <see cref="TimeText"/> into
    /// <see cref="Value"/>, the string <c>SqlLiteral.Format</c> parses. Local noon, so
    /// the date picker's time zone conversions land on the same day.
    /// </summary>
    public DateTimeOffset? DateValue
    {
        get => _date is { } date ? new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0))) : null;
        set
        {
            // The picker writes back every date it is given; only a different day is an edit.
            DateOnly? date = value is { } picked ? DateOnly.FromDateTime(picked.Date) : (DateOnly?)null;
            if (date == _date)
            {
                return;
            }

            _date = date;
            if (date is null)
            {
                _timeText = string.Empty;
            }
            else if (string.IsNullOrWhiteSpace(_timeText))
            {
                _timeText = "00:00:00";
            }

            ComposeDateAndTime();
            OnPropertyChanged(nameof(TimeText));
        }
    }

    /// <summary>
    /// The time half of a date and time value, exactly as typed. It is set on every keystroke, so
    /// it is never reformatted; unfinished text stays put and makes the parameter invalid.
    /// </summary>
    public string TimeText
    {
        get => _timeText;
        set
        {
            if (value == _timeText)
            {
                return;
            }

            _timeText = value;

            // A time on its own means today, once there is a whole time to go with it.
            if (_date is null && IsCompleteTime(value))
            {
                _date = Today;
                OnPropertyChanged(nameof(DateValue));
            }

            ComposeDateAndTime();
        }
    }

    private DateOnly Today => DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

    private static bool IsCompleteTime(string text) => TimeOnly.TryParseExact(
        text.Trim(),
        ["H:mm", "H:mm:ss", "H:mm:ss.FFFFFFF"],
        CultureInfo.InvariantCulture,
        DateTimeStyles.None,
        out _);

    private void ComposeDateAndTime()
    {
        _composing = true;
        try
        {
            string time = _timeText.Trim();
            Value = _date is null && time.Length == 0
                ? string.Empty
                : $"{_date ?? Today:yyyy-MM-dd} {time}".TrimEnd();
        }
        finally
        {
            _composing = false;
        }
    }

    /// <summary>Splits a value that came from somewhere other than the date and time boxes.</summary>
    private void SplitDateAndTime()
    {
        DateTimeOffset? parsed = DateTimeOffset.TryParse(Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset result)
            ? result
            : (DateTimeOffset?)null;
        _date = parsed is { } date ? DateOnly.FromDateTime(date.DateTime) : null;
        _timeText = parsed?.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) ?? string.Empty;
        OnPropertyChanged(nameof(DateValue));
        OnPropertyChanged(nameof(TimeText));
    }

    /// <summary>
    /// Replaces the grid's shape, keeping any rows that still fit (Phase 6 fills this from sys.table_types).
    /// Returns false, and changes nothing, when the grid already has that shape.
    /// </summary>
    public bool SetTableColumns(IEnumerable<TvpColumn> columns)
    {
        List<TvpColumn> shape = columns.ToList();
        if (shape.Select(c => (c.Name, c.DataType)).SequenceEqual(Columns.Select(c => (c.Name, c.DataType))))
        {
            return false;
        }

        Columns.Clear();
        foreach (TvpColumn? column in shape)
        {
            Columns.Add(new TvpColumnItem { Name = column.Name, DataType = column.DataType });
        }

        foreach (TvpRowItem row in Rows)
        {
            SyncRow(row);
        }

        Validate();
        return true;
    }

    public void AddRow()
    {
        TvpRowItem row = new();
        SyncRow(row);
        Rows.Add(row);
        Validate();
    }

    public void RemoveRow(TvpRowItem row)
    {
        Rows.Remove(row);
        Validate();
    }

    private void SyncRow(TvpRowItem row)
    {
        while (row.Cells.Count > Columns.Count)
        {
            row.Cells.RemoveAt(row.Cells.Count - 1);
        }

        for (int i = 0; i < Columns.Count; i++)
        {
            if (i < row.Cells.Count)
            {
                continue;
            }

            row.Cells.Add(new TvpCellItem { ColumnName = Columns[i].Name, DataType = Columns[i].DataType });
        }
    }

    /// <summary>Resets to the value the plan carries, undoing whatever was typed over it.</summary>
    public void ResetToPlanValue()
    {
        string? prefill = PlanRuntimeValue ?? PlanCompiledValue;
        Value = prefill ?? string.Empty;
        IsNull = prefill is null;
        Validate();
    }

    public ParameterBinding ToBinding() => new()
    {
        Name = Name,
        DataType = DataType,
        Value = Value,
        IsNull = IsNull,
        IsTableValued = IsTableValued,
        TableTypeName = TableTypeName,
        Columns = [.. Columns.Select(c => new TvpColumn { Name = c.Name, DataType = c.DataType })],
        Rows = [.. Rows.Select(r => (IReadOnlyList<string?>)[.. r.Cells.Select(c => c.EffectiveValue)])],
    };

    /// <summary>
    /// Validates by composing the literal the batch would actually carry, so the strip cannot
    /// say a value is fine and then have the composer reject it.
    /// </summary>
    public void Validate()
    {
        if (IsTableValued)
        {
            ValidationMessage = string.IsNullOrWhiteSpace(TableTypeName)
                ? "Choose the table type this parameter uses."
                : null;
            OnPropertyChanged(nameof(IsValid));
            return;
        }

        // "14:3" would parse as 14:03, which is not what someone on their way to 14:30 means.
        if (!IsNull
            && EditorKind == ParameterEditorKind.DateTime
            && !string.IsNullOrWhiteSpace(_timeText)
            && !IsCompleteTime(_timeText))
        {
            ValidationMessage = $"'{_timeText.Trim()}' is not a valid time. Use HH:mm or HH:mm:ss, such as 14:30.";
            OnPropertyChanged(nameof(IsValid));
            return;
        }

        LiteralResult literal = SqlLiteral.Format(Value, DataType, IsNull);
        ValidationMessage = literal.IsValid ? null : literal.Error;
        OnPropertyChanged(nameof(IsValid));
    }

    private static bool HasPlanEntry(RequiredParameter parameter) =>
        parameter.TypeSource == ParameterTypeSource.Plan;

    partial void OnValueChanged(string value)
    {
        if (!_composing)
        {
            SplitDateAndTime();
        }

        Validate();
    }

    partial void OnIsNullChanged(bool value) => Validate();

    partial void OnTableTypeNameChanged(string value) => Validate();

    partial void OnDataTypeChanged(string value)
    {
        OnPropertyChanged(nameof(EditorKind));
        Validate();
    }
}

public sealed partial class TvpColumnItem : ObservableObject
{
    public string Name { get; init; } = string.Empty;

    public string DataType { get; init; } = "nvarchar(100)";
}
