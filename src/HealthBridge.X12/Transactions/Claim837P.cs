using System.Globalization;

namespace HealthBridge.X12.Transactions;

public sealed record Address(string Line1, string City, string State, string Zip);

public sealed record BillingProvider(string Name, string Npi, string TaxId, Address Address);

public sealed record ServiceLine(
    string ProcedureCode, decimal Charge, int Units, DateOnly ServiceDate,
    IReadOnlyList<int> DiagnosisPointers, IReadOnlyList<string>? Modifiers = null);

/// <summary>A professional claim (837P), one claim per subscriber.</summary>
public sealed record ProfessionalClaim
{
    public required string PatientControlNumber { get; init; }    // CLM01, comes back on 277/835
    public required Party Submitter { get; init; }
    public required string SubmitterContactName { get; init; }
    public required string SubmitterPhone { get; init; }
    public required Party Receiver { get; init; }
    public required BillingProvider BillingProvider { get; init; }
    public required Person Subscriber { get; init; }
    public required Address SubscriberAddress { get; init; }
    public required Party Payer { get; init; }
    public string PlaceOfService { get; init; } = "11";             // 11 = office
    public string FrequencyCode { get; init; } = "1";               // 1 = original claim
    public required IReadOnlyList<string> DiagnosisCodes { get; init; } // ICD-10, with or without the dot
    public required IReadOnlyList<ServiceLine> Lines { get; init; }

    public decimal TotalCharge => Lines.Sum(l => l.Charge);

    /// <summary>Business-rule checks to run before generating EDI.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Npi.IsValid(BillingProvider.Npi)) errors.Add($"Billing provider NPI '{BillingProvider.Npi}' is invalid.");
        if (DiagnosisCodes.Count is 0 or > 12) errors.Add("A claim needs between 1 and 12 diagnosis codes.");
        if (Lines.Count is 0 or > 50) errors.Add("A claim needs between 1 and 50 service lines.");
        if (PatientControlNumber.Length > 20) errors.Add("Patient control number is limited to 20 characters.");
        foreach (var (line, i) in Lines.Select((l, i) => (l, i + 1)))
        {
            if (line.Charge <= 0) errors.Add($"Line {i}: charge must be positive.");
            if (line.Units <= 0) errors.Add($"Line {i}: units must be positive.");
            if (line.DiagnosisPointers.Count is 0 or > 4 || line.DiagnosisPointers.Any(p => p < 1 || p > DiagnosisCodes.Count))
                errors.Add($"Line {i}: diagnosis pointers must reference 1-4 of the claim's diagnoses.");
        }
        return errors;
    }
}

public static class Claim837P
{
    public const string Guide = "005010X222A1";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Builds one 837P transaction containing all claims (same submitter and receiver).</summary>
    public static string Build(IReadOnlyList<ProfessionalClaim> claims, X12EnvelopeOptions envelope, string batchReference)
    {
        if (claims.Count == 0) throw new ArgumentException("At least one claim is required.", nameof(claims));
        var invalid = claims.SelectMany(c => c.Validate().Select(e => $"{c.PatientControlNumber}: {e}")).ToList();
        if (invalid.Count > 0) throw new ArgumentException("Claims failed validation:\n" + string.Join('\n', invalid));

        var first = claims[0];
        var t = envelope.Timestamp;
        var w = new X12Writer(envelope).BeginGroup("HC", Guide).BeginTransaction("837", Guide);

        w.Segment("BHT", "0019", "00", batchReference, t.ToString("yyyyMMdd", Inv), t.ToString("HHmm", Inv), "CH")
         // 1000A submitter / 1000B receiver
         .Segment("NM1", "41", "2", first.Submitter.Name, "", "", "", "", "46", first.Submitter.Id)
         .Segment("PER", "IC", first.SubmitterContactName, "TE", first.SubmitterPhone)
         .Segment("NM1", "40", "2", first.Receiver.Name, "", "", "", "", "46", first.Receiver.Id);

        var hl = 0;
        foreach (var provider in claims.GroupBy(c => c.BillingProvider.Npi))
        {
            var bp = provider.First().BillingProvider;
            var providerHl = ++hl;
            // 2000A billing provider
            w.Segment("HL", providerHl.ToString(Inv), "", "20", "1")
             .Segment("NM1", "85", "2", bp.Name, "", "", "", "", "XX", bp.Npi)
             .Segment("N3", bp.Address.Line1)
             .Segment("N4", bp.Address.City, bp.Address.State, bp.Address.Zip)
             .Segment("REF", "EI", bp.TaxId);

            foreach (var c in provider)
            {
                // 2000B subscriber (patient is the subscriber, so no 2000C loop)
                w.Segment("HL", (++hl).ToString(Inv), providerHl.ToString(Inv), "22", "0")
                 .Segment("SBR", "P", "18", "", "", "", "", "", "", "CI")
                 .Segment("NM1", "IL", "1", c.Subscriber.LastName, c.Subscriber.FirstName, "", "", "", "MI", c.Subscriber.MemberId)
                 .Segment("N3", c.SubscriberAddress.Line1)
                 .Segment("N4", c.SubscriberAddress.City, c.SubscriberAddress.State, c.SubscriberAddress.Zip)
                 .Segment("DMG", "D8", c.Subscriber.DateOfBirth.ToString("yyyyMMdd", Inv), c.Subscriber.Gender)
                 .Segment("NM1", "PR", "2", c.Payer.Name, "", "", "", "", "PI", c.Payer.Id)
                 // 2300 claim
                 .Segment("CLM", c.PatientControlNumber, Money(c.TotalCharge), "", "",
                     w.Composite(c.PlaceOfService, "B", c.FrequencyCode), "Y", "A", "Y", "Y");

                var hi = c.DiagnosisCodes.Select((dx, i) => w.Composite(i == 0 ? "ABK" : "ABF", dx.Replace(".", ""))).ToArray();
                w.Segment("HI", hi);

                // 2400 service lines
                foreach (var (line, n) in c.Lines.Select((l, i) => (l, i + 1)))
                {
                    var procedure = w.Composite(["HC", line.ProcedureCode, .. (line.Modifiers ?? [])]);
                    w.Segment("LX", n.ToString(Inv))
                     .Segment("SV1", procedure, Money(line.Charge), "UN", line.Units.ToString(Inv), "", "",
                         w.Composite(line.DiagnosisPointers.Select(p => p.ToString(Inv)).ToArray()))
                     .Segment("DTP", "472", "D8", line.ServiceDate.ToString("yyyyMMdd", Inv));
                }
            }
        }

        return w.EndTransaction().EndGroup().Complete();
    }

    private static string Money(decimal value) => value.ToString("0.##", Inv);
}
