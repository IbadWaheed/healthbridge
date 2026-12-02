using System.Globalization;
using HealthBridge.X12.Validation;

namespace HealthBridge.X12.Transactions;

public enum AckStatus { Accepted, AcceptedWithErrors, Rejected, PartiallyAccepted }

public sealed record AckError(string SegmentId, int Position, string Code, int? ElementPosition, string? ElementCode);

public sealed record TransactionAck(string TransactionCode, string ControlNumber, AckStatus Status, IReadOnlyList<AckError> Errors);

public sealed record GroupAck(string FunctionalIdentifier, string GroupControlNumber, AckStatus Status, IReadOnlyList<TransactionAck> Transactions);

/// <summary>Generates and reads 999 implementation acknowledgments.</summary>
public static class Ack999
{
    public const string Guide = "005010X231A1";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Builds a 999 for every functional group in <paramref name="received"/>.</summary>
    public static string Build(X12Document received, X12ValidationResult validation, X12EnvelopeOptions envelope)
    {
        var w = new X12Writer(envelope).BeginGroup("FA", Guide);
        foreach (var gs in received.Interchanges.SelectMany(i => i.Groups))
        {
            w.BeginTransaction("999", Guide)
             .Segment("AK1", gs.FunctionalIdentifier, gs.ControlNumber, gs.Version);

            var accepted = 0;
            foreach (var tx in gs.Transactions)
            {
                w.Segment("AK2", tx.Code, tx.ControlNumber, tx.ImplementationReference);
                var errors = validation.For(tx).Where(i => i.Severity == IssueSeverity.Error && i.Ik3Code is not null).ToList();
                foreach (var e in errors)
                {
                    w.Segment("IK3", e.SegmentId, (e.TransactionPosition ?? 0).ToString(Inv), "", e.Ik3Code);
                    if (e.ElementPosition is not null && e.Ik4Code is not null)
                        w.Segment("IK4", e.ElementPosition.Value.ToString(Inv), "", e.Ik4Code);
                }
                if (errors.Count == 0) { accepted++; w.Segment("IK5", "A"); }
                else w.Segment("IK5", "R", "5");
            }

            var total = gs.Transactions.Count.ToString(Inv);
            var ak901 = accepted == gs.Transactions.Count ? "A" : accepted == 0 ? "R" : "P";
            w.Segment("AK9", ak901, total, total, accepted.ToString(Inv)).EndTransaction();
        }
        return w.EndGroup().Complete();
    }

    /// <summary>Reads a 999 back into per-transaction statuses.</summary>
    public static IReadOnlyList<GroupAck> Parse(X12Document doc)
    {
        var result = new List<GroupAck>();
        foreach (var tx in doc.Transactions.Where(t => t.Code == "999"))
        {
            string fid = "", gcn = "";
            var txs = new List<TransactionAck>();
            string? code = null, control = null;
            var errors = new List<AckError>();
            var status = AckStatus.Rejected;

            foreach (var s in tx.Segments)
            {
                switch (s.Id)
                {
                    case "AK1": fid = s[1]; gcn = s[2]; break;
                    case "AK2": code = s[1]; control = s[2]; errors = []; break;
                    case "IK3":
                        errors.Add(new AckError(s[1], int.TryParse(s[2], out var p) ? p : 0, s[4], null, null));
                        break;
                    case "IK4" when errors.Count > 0:
                        errors[^1] = errors[^1] with
                        {
                            ElementPosition = int.TryParse(s.Component(1, 1, doc.Delimiters.Component), out var ep) ? ep : null,
                            ElementCode = s[3],
                        };
                        break;
                    case "IK5":
                        txs.Add(new TransactionAck(code ?? "", control ?? "", Map(s[1]), errors));
                        break;
                    case "AK9": status = Map(s[1]); break;
                }
            }
            result.Add(new GroupAck(fid, gcn, status, txs));
        }
        return result;
    }

    private static AckStatus Map(string code) => code switch
    {
        "A" => AckStatus.Accepted,
        "E" => AckStatus.AcceptedWithErrors,
        "P" => AckStatus.PartiallyAccepted,
        _ => AckStatus.Rejected,
    };
}
