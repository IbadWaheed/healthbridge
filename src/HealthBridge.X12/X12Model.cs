namespace HealthBridge.X12;

/// <summary>Separators used by an interchange. They are declared by the ISA segment itself.</summary>
public sealed record X12Delimiters(char Element, char Component, char Segment, char? Repetition)
{
    public static readonly X12Delimiters Default = new('*', ':', '~', '^');
}

/// <summary>One X12 segment, e.g. <c>NM1*IL*1*DOE*JANE****MI*W123</c>.</summary>
public sealed class X12Segment
{
    private readonly string[] _elements;

    public X12Segment(string id, IReadOnlyList<string> elements, int position)
    {
        Id = id;
        _elements = [id, .. elements];
        Position = position;
    }

    public string Id { get; }

    /// <summary>1-based position of the segment in the whole document.</summary>
    public int Position { get; }

    /// <summary>Number of data elements (excluding the segment id).</summary>
    public int ElementCount => _elements.Length - 1;

    /// <summary>Element by X12 reference number (NM103 => this[3]). Missing elements return "".</summary>
    public string this[int index] => index > 0 && index < _elements.Length ? _elements[index] : string.Empty;

    /// <summary>Component of a composite element, e.g. SV101-2 => Component(1, 2).</summary>
    public string Component(int element, int component, char separator)
    {
        var parts = this[element].Split(separator);
        return component > 0 && component <= parts.Length ? parts[component - 1] : string.Empty;
    }

    public string ToString(X12Delimiters d) => string.Join(d.Element, _elements) + d.Segment;

    public override string ToString() => ToString(X12Delimiters.Default);
}

/// <summary>A transaction set between ST and SE (inclusive).</summary>
public sealed class X12Transaction
{
    public required X12Segment Header { get; init; }
    public X12Segment? Trailer { get; set; }
    public List<X12Segment> Segments { get; } = [];

    /// <summary>ST01, e.g. "270", "837".</summary>
    public string Code => Header[1];

    /// <summary>ST02.</summary>
    public string ControlNumber => Header[2];

    /// <summary>ST03 implementation guide, e.g. "005010X222A1".</summary>
    public string ImplementationReference => Header[3];

    /// <summary>Position of a segment inside this transaction (ST = 1), as used by 999 IK3.</summary>
    public int PositionOf(X12Segment segment) => Segments.IndexOf(segment) + 1;
}

/// <summary>A functional group between GS and GE.</summary>
public sealed class X12FunctionalGroup
{
    public required X12Segment Header { get; init; }
    public X12Segment? Trailer { get; set; }
    public List<X12Transaction> Transactions { get; } = [];

    public string FunctionalIdentifier => Header[1];
    public string ControlNumber => Header[6];
    public string Version => Header[8];
}

/// <summary>An interchange between ISA and IEA.</summary>
public sealed class X12Interchange
{
    public required X12Segment Header { get; init; }
    public X12Segment? Trailer { get; set; }
    public List<X12FunctionalGroup> Groups { get; } = [];

    public string SenderId => Header[6].Trim();
    public string ReceiverId => Header[8].Trim();
    public string ControlNumber => Header[13];
    public bool IsProduction => Header[15] == "P";
}

/// <summary>A parsed X12 file: flat segment list plus the envelope tree.</summary>
public sealed class X12Document
{
    public required X12Delimiters Delimiters { get; init; }
    public List<X12Segment> Segments { get; } = [];
    public List<X12Interchange> Interchanges { get; } = [];

    public IEnumerable<X12Transaction> Transactions =>
        Interchanges.SelectMany(i => i.Groups).SelectMany(g => g.Transactions);

    public override string ToString() => string.Concat(Segments.Select(s => s.ToString(Delimiters)));
}

public sealed class X12ParseException(string message, int segmentPosition) : Exception(message)
{
    public int SegmentPosition { get; } = segmentPosition;
}
