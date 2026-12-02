using System.Globalization;

namespace HealthBridge.X12.Transactions;

public sealed record Party(string Name, string Id);

public sealed record Person(string FirstName, string LastName, DateOnly DateOfBirth, string Gender, string MemberId);

/// <summary>A 270 eligibility inquiry for one subscriber.</summary>
public sealed record EligibilityInquiry
{
    public required Party Payer { get; init; }           // 2100A, NM1*PR, PI qualifier
    public required Party Provider { get; init; }        // 2100B, NM1*1P, XX = NPI
    public required Person Subscriber { get; init; }     // 2100C
    public required string TraceNumber { get; init; }    // TRN02, echoed back in the 271
    public string OriginatorId { get; init; } = "9000000001";
    public DateOnly ServiceDate { get; init; } = DateOnly.FromDateTime(DateTime.UtcNow);
    public IReadOnlyList<string> ServiceTypeCodes { get; init; } = ["30"]; // 30 = health benefit plan coverage
}

public static class Eligibility270
{
    public const string Guide = "005010X279A1";

    public static string Build(EligibilityInquiry q, X12EnvelopeOptions envelope)
    {
        var w = new X12Writer(envelope).BeginGroup("HS", Guide).BeginTransaction("270", Guide);
        var now = envelope.Timestamp;
        w.Segment("BHT", "0022", "13", q.TraceNumber, now.ToString("yyyyMMdd", Inv), now.ToString("HHmm", Inv))
         .Segment("HL", "1", "", "20", "1")
         .Segment("NM1", "PR", "2", q.Payer.Name, "", "", "", "", "PI", q.Payer.Id)
         .Segment("HL", "2", "1", "21", "1")
         .Segment("NM1", "1P", "2", q.Provider.Name, "", "", "", "", "XX", q.Provider.Id)
         .Segment("HL", "3", "2", "22", "0")
         .Segment("TRN", "1", q.TraceNumber, q.OriginatorId)
         .Segment("NM1", "IL", "1", q.Subscriber.LastName, q.Subscriber.FirstName, "", "", "", "MI", q.Subscriber.MemberId)
         .Segment("DMG", "D8", q.Subscriber.DateOfBirth.ToString("yyyyMMdd", Inv), q.Subscriber.Gender)
         .Segment("DTP", "291", "D8", q.ServiceDate.ToString("yyyyMMdd", Inv));
        foreach (var code in q.ServiceTypeCodes) w.Segment("EQ", code);
        return w.EndTransaction().EndGroup().Complete();
    }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
}

public sealed record Benefit(
    string Code, string Description, string? CoverageLevel, string? ServiceType, string? PlanName,
    string? TimePeriod, decimal? Amount, decimal? Percent, bool? InNetwork, IReadOnlyList<string> Messages);

public sealed record EligibilityRejection(string ReasonCode, string Reason, string FollowUp);

/// <summary>The useful content of a 271 response, flattened for an API or UI.</summary>
public sealed record EligibilityResult
{
    public string? TraceNumber { get; init; }
    public Party? Payer { get; init; }
    public string? SubscriberName { get; init; }
    public string? MemberId { get; init; }
    public DateOnly? PlanBegin { get; init; }
    public bool IsActive => Benefits.Any(b => b.Code == "1");
    public IReadOnlyList<Benefit> Benefits { get; init; } = [];
    public IReadOnlyList<EligibilityRejection> Rejections { get; init; } = [];
}

public static class Eligibility271
{
    public const string Guide = Eligibility270.Guide;

    // Subset of EB01 codes from the X279 guide.
    private static readonly Dictionary<string, string> BenefitCodes = new()
    {
        ["1"] = "Active coverage", ["6"] = "Inactive", ["A"] = "Co-insurance", ["B"] = "Co-payment",
        ["C"] = "Deductible", ["D"] = "Benefit description", ["F"] = "Limitations", ["G"] = "Out of pocket (stop loss)",
        ["I"] = "Non-covered", ["L"] = "Primary care provider", ["R"] = "Other or additional payer",
        ["U"] = "Contact following entity for information", ["V"] = "Cannot process", ["Y"] = "Spend down",
    };

    private static readonly Dictionary<string, string> TimePeriods = new()
    {
        ["6"] = "Hour", ["7"] = "Day", ["21"] = "Years", ["22"] = "Service year", ["23"] = "Calendar year",
        ["24"] = "Year to date", ["25"] = "Contract", ["26"] = "Episode", ["27"] = "Visit", ["29"] = "Remaining", ["32"] = "Lifetime",
    };

    private static readonly Dictionary<string, string> RejectReasons = new()
    {
        ["15"] = "Required application data missing", ["42"] = "Unable to respond at current time",
        ["43"] = "Invalid/missing provider identification", ["58"] = "Invalid/missing date of birth",
        ["72"] = "Invalid/missing subscriber/insured ID", ["73"] = "Invalid/missing subscriber/insured name",
        ["75"] = "Subscriber/insured not found", ["76"] = "Duplicate subscriber/insured ID number",
    };

    public static EligibilityResult Parse(X12Document doc)
    {
        var tx = doc.Transactions.FirstOrDefault(t => t.Code == "271")
                 ?? throw new X12ParseException("Document contains no 271 transaction.", 1);

        Party? payer = null;
        string? name = null, member = null, trace = null;
        DateOnly? planBegin = null;
        var benefits = new List<(X12Segment Eb, List<string> Msgs)>();
        var rejections = new List<EligibilityRejection>();

        foreach (var s in tx.Segments)
        {
            switch (s.Id)
            {
                case "NM1" when s[1] == "PR":
                    payer = new Party(s[3], s[9]);
                    break;
                case "NM1" when s[1] == "IL":
                    name = $"{s[4]} {s[3]}".Trim();
                    member = s[9];
                    break;
                case "TRN" when s[1] == "2":
                    trace = s[2];
                    break;
                case "DTP" when s[1] is "346" or "356" && s[2] == "D8":
                    planBegin ??= ParseDate(s[3]);
                    break;
                case "DTP" when s[1] == "291" && s[2] == "RD8":
                    planBegin ??= ParseDate(s[3].Split('-')[0]);
                    break;
                case "AAA":
                    rejections.Add(new EligibilityRejection(s[3], RejectReasons.GetValueOrDefault(s[3], "Rejected"), s[4]));
                    break;
                case "EB":
                    benefits.Add((s, []));
                    break;
                case "MSG" when benefits.Count > 0:
                    benefits[^1].Msgs.Add(s[1]);
                    break;
            }
        }

        return new EligibilityResult
        {
            TraceNumber = trace,
            Payer = payer,
            SubscriberName = name,
            MemberId = member,
            PlanBegin = planBegin,
            Rejections = rejections,
            Benefits = benefits.Select(b => new Benefit(
                b.Eb[1], BenefitCodes.GetValueOrDefault(b.Eb[1], "Other"),
                NullIfEmpty(b.Eb[2]), NullIfEmpty(b.Eb[3]), NullIfEmpty(b.Eb[5]),
                TimePeriods.GetValueOrDefault(b.Eb[6]),
                ParseDecimal(b.Eb[7]), ParseDecimal(b.Eb[8]),
                b.Eb[12] switch { "Y" => true, "N" => false, _ => null },
                b.Msgs)).ToList(),
        };
    }

    private static string? NullIfEmpty(string v) => v.Length == 0 ? null : v;

    private static decimal? ParseDecimal(string v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateOnly? ParseDate(string v) =>
        DateOnly.TryParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
