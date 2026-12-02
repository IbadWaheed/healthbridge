using HealthBridge.X12;
using HealthBridge.X12.Transactions;
using Microsoft.Extensions.Options;

namespace HealthBridge.Api.Services;

public sealed class EdiOptions
{
    public string SenderId { get; set; } = "HEALTHBRIDGE";
    public string ReceiverId { get; set; } = "DEMOCLEARING";
    public string SubmitterName { get; set; } = "HEALTHBRIDGE DEMO";
    public string SubmitterContact { get; set; } = "EDI SUPPORT";
    public string SubmitterPhone { get; set; } = "5555550100";
    public string BillingProviderName { get; set; } = "DEMO FAMILY CLINIC";
    public string BillingProviderNpi { get; set; } = "1234567893";   // CMS sample NPI (valid check digit)
    public string BillingProviderTaxId { get; set; } = "123456789";
    public string BillingAddress { get; set; } = "1 Health Way";
    public string BillingCity { get; set; } = "Austin";
    public string BillingState { get; set; } = "TX";
    public string BillingZip { get; set; } = "78701";
    public bool Production { get; set; }
    public int SubmissionIntervalSeconds { get; set; } = 10;
}

/// <summary>Real-time eligibility (270 in, 271 out). Swap the mock for a clearinghouse HTTP client in production.</summary>
public interface IEligibilityGateway
{
    Task<string> SendAsync(string request270, CancellationToken ct);
}

/// <summary>
/// Deterministic payer simulator so the whole flow runs offline. Members whose id starts with "X"
/// are "not found" (AAA*75). Everyone else has active coverage with a copay, deductible and coinsurance.
/// </summary>
public sealed class MockEligibilityGateway(IOptions<EdiOptions> options) : IEligibilityGateway
{
    public Task<string> SendAsync(string request270, CancellationToken ct)
    {
        var req = X12Parser.Parse(request270).Transactions.Single(t => t.Code == "270");
        var payer = req.Segments.First(s => s.Id == "NM1" && s[1] == "PR");
        var provider = req.Segments.First(s => s.Id == "NM1" && s[1] == "1P");
        var sub = req.Segments.First(s => s.Id == "NM1" && s[1] == "IL");
        var trn = req.Segments.First(s => s.Id == "TRN");
        var dmg = req.Segments.FirstOrDefault(s => s.Id == "DMG");
        var o = options.Value;

        var w = new X12Writer(new X12EnvelopeOptions { SenderId = o.ReceiverId, ReceiverId = o.SenderId })
            .BeginGroup("HB", Eligibility271.Guide).BeginTransaction("271", Eligibility271.Guide)
            .Segment("BHT", "0022", "11", trn[2], DateTime.UtcNow.ToString("yyyyMMdd"), DateTime.UtcNow.ToString("HHmm"))
            .Segment("HL", "1", "", "20", "1")
            .Segment("NM1", "PR", "2", payer[3], "", "", "", "", "PI", payer[9])
            .Segment("HL", "2", "1", "21", "1")
            .Segment("NM1", "1P", "2", provider[3], "", "", "", "", "XX", provider[9])
            .Segment("HL", "3", "2", "22", "0")
            .Segment("TRN", "2", trn[2], trn[3])
            .Segment("NM1", "IL", "1", sub[3], sub[4], "", "", "", "MI", sub[9]);

        if (sub[9].StartsWith('X'))
        {
            w.Segment("AAA", "N", "", "75", "C");
        }
        else
        {
            if (dmg is not null) w.Segment("DMG", "D8", dmg[2], dmg[3]);
            w.Segment("DTP", "346", "D8", $"{DateTime.UtcNow.Year}0101")
             .Segment("EB", "1", "IND", "30", "HM", "DEMO PPO GOLD")
             .Segment("EB", "B", "IND", "98", "HM", "", "27", "25", "", "", "", "", "Y")
             .Segment("MSG", "Primary care office visit copay")
             .Segment("EB", "C", "IND", "30", "HM", "", "23", "1500", "", "", "", "", "Y")
             .Segment("EB", "C", "IND", "30", "HM", "", "29", "350", "", "", "", "", "Y")
             .Segment("EB", "A", "IND", "30", "HM", "", "27", "", "0.2", "", "", "", "Y")
             .Segment("EB", "G", "IND", "30", "HM", "", "23", "6000", "", "", "", "", "Y");
        }

        return Task.FromResult(w.EndTransaction().EndGroup().Complete());
    }
}
