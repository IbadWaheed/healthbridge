using System.Globalization;
using System.Text;

namespace HealthBridge.X12;

/// <summary>Envelope settings for an outgoing interchange.</summary>
public sealed record X12EnvelopeOptions
{
    public required string SenderId { get; init; }
    public required string ReceiverId { get; init; }
    public string SenderQualifier { get; init; } = "ZZ";
    public string ReceiverQualifier { get; init; } = "ZZ";
    public int InterchangeControlNumber { get; init; } = 1;
    public int GroupControlNumber { get; init; } = 1;
    public bool Production { get; init; }
    public bool RequestAcknowledgment { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Builds X12 text segment by segment. It keeps the control numbers and segment counts that
/// SE, GE and IEA need, so callers never compute them by hand.
/// </summary>
public sealed class X12Writer
{
    private readonly StringBuilder _sb = new();
    private readonly X12Delimiters _d;
    private readonly X12EnvelopeOptions _env;
    private int _groupCount, _transactionCount, _segmentCount;
    private string? _currentTransactionControl;

    public X12Writer(X12EnvelopeOptions envelope, X12Delimiters? delimiters = null)
    {
        _env = envelope;
        _d = delimiters ?? X12Delimiters.Default;
        WriteIsa();
    }

    /// <summary>Writes a segment. Trailing empty elements are removed, as the standard requires.</summary>
    public X12Writer Segment(string id, params string?[] elements)
    {
        var last = elements.Length - 1;
        while (last >= 0 && string.IsNullOrEmpty(elements[last])) last--;
        _sb.Append(id);
        for (var i = 0; i <= last; i++)
        {
            _sb.Append(_d.Element);
            // Component separators are allowed here: composites arrive pre-joined by Composite().
            _sb.Append(Clean(elements[i], allowComponent: true));
        }
        _sb.Append(_d.Segment).Append('\n');
        if (_currentTransactionControl is not null) _segmentCount++;
        return this;
    }

    /// <summary>Joins composite components with the component separator.</summary>
    public string Composite(params string?[] components)
    {
        var last = components.Length - 1;
        while (last >= 0 && string.IsNullOrEmpty(components[last])) last--;
        return string.Join(_d.Component, components[..(last + 1)].Select(c => Clean(c)));
    }

    public X12Writer BeginGroup(string functionalId, string version)
    {
        _groupCount++;
        _transactionCount = 0;
        return Segment("GS", functionalId, _env.SenderId, _env.ReceiverId,
            _env.Timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            _env.Timestamp.ToString("HHmm", CultureInfo.InvariantCulture),
            (_env.GroupControlNumber + _groupCount - 1).ToString(CultureInfo.InvariantCulture), "X", version);
    }

    public X12Writer BeginTransaction(string code, string implementationReference)
    {
        _transactionCount++;
        _currentTransactionControl = _transactionCount.ToString("D4", CultureInfo.InvariantCulture);
        _segmentCount = 0;
        return Segment("ST", code, _currentTransactionControl, implementationReference);
    }

    public X12Writer EndTransaction()
    {
        var control = _currentTransactionControl ?? throw new InvalidOperationException("No open transaction.");
        Segment("SE", (_segmentCount + 1).ToString(CultureInfo.InvariantCulture), control);
        _currentTransactionControl = null;
        return this;
    }

    public X12Writer EndGroup() =>
        Segment("GE", _transactionCount.ToString(CultureInfo.InvariantCulture),
            (_env.GroupControlNumber + _groupCount - 1).ToString(CultureInfo.InvariantCulture));

    public string Complete()
    {
        Segment("IEA", _groupCount.ToString(CultureInfo.InvariantCulture), IsaControl());
        return _sb.ToString();
    }

    private void WriteIsa()
    {
        // ISA is fixed-width and carries the delimiters themselves, so it is written verbatim.
        var t = _env.Timestamp;
        string[] isa =
        [
            "ISA", "00", new string(' ', 10), "00", new string(' ', 10),
            Pad(_env.SenderQualifier, 2), Pad(_env.SenderId, 15),
            Pad(_env.ReceiverQualifier, 2), Pad(_env.ReceiverId, 15),
            t.ToString("yyMMdd", CultureInfo.InvariantCulture), t.ToString("HHmm", CultureInfo.InvariantCulture),
            (_d.Repetition ?? 'U').ToString(), "00501", IsaControl(),
            _env.RequestAcknowledgment ? "1" : "0", _env.Production ? "P" : "T", _d.Component.ToString(),
        ];
        _sb.Append(string.Join(_d.Element, isa)).Append(_d.Segment).Append('\n');
    }

    private string IsaControl() => _env.InterchangeControlNumber.ToString("D9", CultureInfo.InvariantCulture);

    private static string Pad(string value, int length) =>
        value.Length > length ? throw new ArgumentException($"'{value}' is longer than {length} characters.") : value.PadRight(length);

    // Delimiter characters inside data would corrupt the file, so they are stripped.
    private string Clean(string? value, bool allowComponent = false) =>
        value is null ? string.Empty
            : new string(value.Where(c => c != _d.Element && c != _d.Segment && c != _d.Repetition
                                          && (allowComponent || c != _d.Component)).ToArray());
}
