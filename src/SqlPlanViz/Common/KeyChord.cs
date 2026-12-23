namespace SqlPlanViz.Common;

/// <summary>
/// G-chords (Sagaro app standard §10): G, then a view's letter within 1200ms. Pure logic with an
/// injected clock, so the timing is unit-tested; the page decides when a chord may start (never
/// while a text field has focus).
/// </summary>
public sealed class KeyChord
{
    /// <summary>The second key must come within this long of the G.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(1200);

    private readonly Func<DateTime> _now;
    private DateTime? _startedAt;

    public KeyChord(Func<DateTime> now) => _now = now;

    /// <summary>True between a G and the key that completes (or abandons) the chord.</summary>
    public bool IsPending => _startedAt is { } started && _now() - started <= Window;

    /// <summary>
    /// Feeds a letter (A–Z, upper case). Returns the completed chord's second letter, or null.
    /// <paramref name="consumed"/> is true when the key belonged to the chord, so it must not
    /// also act on its own (the canvas's F is fit, but G F is the Fix view).
    /// </summary>
    public char? Press(char letter, out bool consumed)
    {
        letter = char.ToUpperInvariant(letter);
        if (IsPending)
        {
            _startedAt = null;
            consumed = true;
            return letter == 'G' ? null : letter;
        }

        _startedAt = null;
        if (letter == 'G')
        {
            _startedAt = _now();
            consumed = true;
            return null;
        }

        consumed = false;
        return null;
    }

    /// <summary>Abandons a pending chord (focus moved, a modifier was used).</summary>
    public void Reset() => _startedAt = null;
}
