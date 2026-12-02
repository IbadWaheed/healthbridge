using System.Globalization;

namespace HealthBridge.X12.Validation;

public enum IssueSeverity { Warning, Error }

/// <summary>A single validation finding, located precisely enough to build a 999 IK3/IK4.</summary>
public sealed record X12Issue(
    IssueSeverity Severity,
    string Code,
    string Message,
    string SegmentId,
    int DocumentPosition,
    int? TransactionPosition = null,
    int? ElementPosition = null,
    string? TransactionControlNumber = null,
    string? Ik3Code = null,
    string? Ik4Code = null);

public sealed class X12ValidationResult
{
    public List<X12Issue> Issues { get; } = [];
    public bool IsValid => Issues.All(i => i.Severity != IssueSeverity.Error);

    public IEnumerable<X12Issue> For(X12Transaction tx) =>
        Issues.Where(i => i.TransactionControlNumber == tx.ControlNumber);
}

/// <summary>
/// Structural validation: envelope control numbers and counts, plus required-segment rules for the
/// supported implementation guides. It is not a full SNIP validator, but it catches the errors that
/// clearinghouses reject most often.
/// </summary>
public static class X12Validator
{
    private static readonly Dictionary<string, (string Guide, string[] Required)> Rules = new()
    {
        ["270"] = ("005010X279A1", ["BHT", "HL", "NM1", "EQ"]),
        ["271"] = ("005010X279A1", ["BHT", "HL", "NM1"]),
        ["837"] = ("005010X222A1", ["BHT", "NM1", "HL", "SBR", "CLM", "HI", "LX", "SV1"]),
        ["999"] = ("005010X231A1", ["AK1", "AK9"]),
    };

    public static X12ValidationResult Validate(X12Document doc)
    {
        var result = new X12ValidationResult();
        foreach (var isa in doc.Interchanges)
        {
            if (isa.Trailer is null)
                Error(result, "ISA_UNCLOSED", "Interchange has no IEA trailer.", isa.Header);
            else
            {
                if (isa.Trailer[2] != isa.ControlNumber)
                    Error(result, "IEA02_MISMATCH", $"IEA02 '{isa.Trailer[2]}' does not match ISA13 '{isa.ControlNumber}'.", isa.Trailer, element: 2);
                if (ParseInt(isa.Trailer[1]) != isa.Groups.Count)
                    Error(result, "IEA01_COUNT", $"IEA01 says {isa.Trailer[1]} group(s) but {isa.Groups.Count} found.", isa.Trailer, element: 1);
            }

            foreach (var gs in isa.Groups)
            {
                if (gs.Trailer is null)
                    Error(result, "GS_UNCLOSED", "Functional group has no GE trailer.", gs.Header);
                else
                {
                    if (gs.Trailer[2] != gs.ControlNumber)
                        Error(result, "GE02_MISMATCH", $"GE02 '{gs.Trailer[2]}' does not match GS06 '{gs.ControlNumber}'.", gs.Trailer, element: 2);
                    if (ParseInt(gs.Trailer[1]) != gs.Transactions.Count)
                        Error(result, "GE01_COUNT", $"GE01 says {gs.Trailer[1]} transaction(s) but {gs.Transactions.Count} found.", gs.Trailer, element: 1);
                }

                foreach (var tx in gs.Transactions) ValidateTransaction(result, tx);
            }
        }
        return result;
    }

    private static void ValidateTransaction(X12ValidationResult result, X12Transaction tx)
    {
        var cn = tx.ControlNumber;
        if (tx.Trailer is null)
        {
            Error(result, "ST_UNCLOSED", "Transaction set has no SE trailer.", tx.Header, tx, ik3: "3");
            return;
        }

        if (tx.Trailer[2] != cn)
            Error(result, "SE02_MISMATCH", $"SE02 '{tx.Trailer[2]}' does not match ST02 '{cn}'.", tx.Trailer, tx, element: 2, ik3: "8", ik4: "7");
        if (ParseInt(tx.Trailer[1]) != tx.Segments.Count)
            Error(result, "SE01_COUNT", $"SE01 says {tx.Trailer[1]} segments but {tx.Segments.Count} found.", tx.Trailer, tx, element: 1, ik3: "8", ik4: "7");

        if (!Rules.TryGetValue(tx.Code, out var rule)) return;

        if (!string.IsNullOrEmpty(tx.ImplementationReference) && tx.ImplementationReference != rule.Guide)
            result.Issues.Add(new X12Issue(IssueSeverity.Warning, "ST03_GUIDE",
                $"Expected implementation guide {rule.Guide} but found {tx.ImplementationReference}.",
                "ST", tx.Header.Position, 1, 3, cn));

        foreach (var required in rule.Required.Where(r => tx.Segments.All(s => s.Id != r)))
            Error(result, "SEGMENT_MISSING", $"Required segment {required} is missing.", tx.Header, tx, ik3: "3", segmentIdOverride: required);

        if (tx.Code == "837") ValidateClaims(result, tx);
    }

    private static void ValidateClaims(X12ValidationResult result, X12Transaction tx)
    {
        // Each CLM total must equal the sum of its SV1 line charges (a very common rejection).
        for (var i = 0; i < tx.Segments.Count; i++)
        {
            var clm = tx.Segments[i];
            if (clm.Id != "CLM") continue;
            decimal lines = 0;
            for (var j = i + 1; j < tx.Segments.Count && tx.Segments[j].Id is not ("CLM" or "SE" or "HL"); j++)
                if (tx.Segments[j].Id == "SV1" && decimal.TryParse(tx.Segments[j][2], NumberStyles.Number, CultureInfo.InvariantCulture, out var c))
                    lines += c;

            if (!decimal.TryParse(clm[2], NumberStyles.Number, CultureInfo.InvariantCulture, out var total))
                Error(result, "CLM02_INVALID", $"CLM02 '{clm[2]}' is not a valid amount.", clm, tx, element: 2, ik3: "8", ik4: "6");
            else if (total != lines)
                Error(result, "CLM02_BALANCE", $"Claim {clm[1]} total {total} does not equal service line sum {lines}.", clm, tx, element: 2, ik3: "8", ik4: "I12");
        }

        foreach (var nm1 in tx.Segments.Where(s => s.Id == "NM1" && s[8] == "XX"))
            if (!Npi.IsValid(nm1[9]))
                Error(result, "NPI_INVALID", $"NPI '{nm1[9]}' fails the check-digit test.", nm1, tx, element: 9, ik3: "8", ik4: "7");
    }

    private static void Error(X12ValidationResult r, string code, string message, X12Segment seg, X12Transaction? tx = null,
        int? element = null, string? ik3 = null, string? ik4 = null, string? segmentIdOverride = null) =>
        r.Issues.Add(new X12Issue(IssueSeverity.Error, code, message, segmentIdOverride ?? seg.Id, seg.Position,
            tx is null ? null : (segmentIdOverride is null ? tx.PositionOf(seg) : tx.Segments.Count), element, tx?.ControlNumber, ik3, ik4));

    private static int ParseInt(string value) => int.TryParse(value, out var n) ? n : -1;
}
