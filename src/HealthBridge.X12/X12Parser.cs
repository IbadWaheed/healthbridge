namespace HealthBridge.X12;

/// <summary>
/// Parses raw X12 text. Delimiters are read from the fixed-width ISA segment, so files using
/// any separators (*, |, ~, newline terminators...) are handled.
/// </summary>
public static class X12Parser
{
    private const int IsaLength = 106;

    public static X12Document Parse(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var text = raw.TrimStart('﻿', ' ', '\r', '\n', '\t');
        if (text.Length < IsaLength || !text.StartsWith("ISA", StringComparison.Ordinal))
            throw new X12ParseException("Input does not start with a valid ISA segment (expected 106 characters).", 1);

        var delimiters = ReadDelimiters(text);
        var doc = new X12Document { Delimiters = delimiters };

        var position = 0;
        foreach (var chunk in text.Split(delimiters.Segment))
        {
            var segmentText = chunk.Trim('\r', '\n', ' ', '\t');
            if (segmentText.Length == 0) continue;
            position++;
            var parts = segmentText.Split(delimiters.Element);
            var id = parts[0];
            if (id.Length is < 2 or > 3 || !id.All(char.IsAsciiLetterOrDigit))
                throw new X12ParseException($"Invalid segment identifier '{id}'.", position);
            doc.Segments.Add(new X12Segment(id, parts[1..], position));
        }

        BuildEnvelopes(doc);
        return doc;
    }

    public static X12Document ParseFile(string path) => Parse(File.ReadAllText(path));

    private static X12Delimiters ReadDelimiters(string text)
    {
        var element = text[3];
        var component = text[104];
        var segment = text[105];
        // ISA11 is the repetition separator from version 00501 onward (it was a standards id before).
        var isa11 = text[82];
        char? repetition = char.IsAsciiLetterOrDigit(isa11) ? null : isa11;

        if (element == component || element == segment || component == segment)
            throw new X12ParseException("ISA declares duplicate delimiters.", 1);
        return new X12Delimiters(element, component, segment, repetition);
    }

    private static void BuildEnvelopes(X12Document doc)
    {
        X12Interchange? isa = null;
        X12FunctionalGroup? gs = null;
        X12Transaction? st = null;

        foreach (var s in doc.Segments)
        {
            switch (s.Id)
            {
                case "ISA":
                    if (isa is not null && isa.Trailer is null)
                        throw new X12ParseException("ISA found before the previous interchange was closed by IEA.", s.Position);
                    isa = new X12Interchange { Header = s };
                    doc.Interchanges.Add(isa);
                    break;
                case "IEA":
                    Require(isa, "IEA without ISA", s).Trailer = s;
                    break;
                case "GS":
                    gs = new X12FunctionalGroup { Header = s };
                    Require(isa, "GS outside an interchange", s).Groups.Add(gs);
                    break;
                case "GE":
                    Require(gs, "GE without GS", s).Trailer = s;
                    break;
                case "ST":
                    st = new X12Transaction { Header = s };
                    st.Segments.Add(s);
                    Require(gs, "ST outside a functional group", s).Transactions.Add(st);
                    break;
                case "SE":
                    var current = Require(st, "SE without ST", s);
                    current.Segments.Add(s);
                    current.Trailer = s;
                    st = null;
                    break;
                default:
                    if (st is null)
                        throw new X12ParseException($"Segment {s.Id} appears outside a transaction set.", s.Position);
                    st.Segments.Add(s);
                    break;
            }
        }
    }

    private static T Require<T>(T? value, string message, X12Segment s) where T : class =>
        value ?? throw new X12ParseException(message + ".", s.Position);
}
