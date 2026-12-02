using HealthBridge.X12.Transactions;
using HealthBridge.X12.Validation;

namespace HealthBridge.X12.Tests;

public class ParserAndWriterTests
{
    [Fact]
    public void Writer_produces_fixed_width_isa_that_the_parser_reads_back()
    {
        var x12 = Eligibility270.Build(Samples.Inquiry(), Samples.Envelope());

        Assert.Equal(106, x12.IndexOf('~') + 1);
        var doc = X12Parser.Parse(x12);
        Assert.Equal(new X12Delimiters('*', ':', '~', '^'), doc.Delimiters);
        Assert.Equal("000000042", doc.Interchanges[0].ControlNumber);
        Assert.Equal("SENDER01", doc.Interchanges[0].SenderId);
        Assert.False(doc.Interchanges[0].IsProduction);
    }

    [Fact]
    public void Parser_detects_non_default_delimiters()
    {
        var doc = X12Parser.Parse(Samples.Response271);

        Assert.Equal('|', doc.Delimiters.Element);
        Assert.Equal('>', doc.Delimiters.Component);
        Assert.Equal('\n', doc.Delimiters.Segment);
        Assert.Single(doc.Transactions);
        Assert.True(X12Validator.Validate(doc).IsValid);
    }

    [Fact]
    public void Writer_strips_delimiters_from_data_and_trailing_empty_elements()
    {
        var x12 = new X12Writer(Samples.Envelope()).BeginGroup("HS", "005010X279A1").BeginTransaction("270", "005010X279A1")
            .Segment("NM1", "IL", "1", "O*BRIEN~", "", "")
            .EndTransaction().EndGroup().Complete();

        Assert.Contains("NM1*IL*1*OBRIEN~", x12);
    }

    [Theory]
    [InlineData("")]
    [InlineData("GS*HS*A*B~")]
    public void Parser_rejects_input_without_isa(string input) =>
        Assert.Throws<X12ParseException>(() => X12Parser.Parse(input));

    [Fact]
    public void Parser_reports_segment_outside_transaction()
    {
        var x12 = Eligibility270.Build(Samples.Inquiry(), Samples.Envelope()).Replace("GS*", "REF*X~GS*");
        var ex = Assert.Throws<X12ParseException>(() => X12Parser.Parse(x12));
        Assert.Equal(2, ex.SegmentPosition);
    }
}

public class EligibilityTests
{
    [Fact]
    public void Builds_270_with_expected_loops_and_counts()
    {
        var doc = X12Parser.Parse(Eligibility270.Build(Samples.Inquiry(), Samples.Envelope()));
        var tx = Assert.Single(doc.Transactions);

        Assert.Equal("270", tx.Code);
        Assert.Equal(["ST", "BHT", "HL", "NM1", "HL", "NM1", "HL", "TRN", "NM1", "DMG", "DTP", "EQ", "SE"], tx.Segments.Select(s => s.Id));
        Assert.Equal(tx.Segments.Count.ToString(), tx.Trailer![1]);
        Assert.True(X12Validator.Validate(doc).IsValid);
    }

    [Fact]
    public void Parses_271_benefits()
    {
        var result = Eligibility271.Parse(X12Parser.Parse(Samples.Response271));

        Assert.True(result.IsActive);
        Assert.Equal("TRACE0001", result.TraceNumber);
        Assert.Equal("JANE SAMPLE", result.SubscriberName);
        Assert.Equal(new DateOnly(2026, 1, 1), result.PlanBegin);

        var copay = Assert.Single(result.Benefits, b => b.Code == "B");
        Assert.Equal(25m, copay.Amount);
        Assert.Equal("Visit", copay.TimePeriod);
        Assert.True(copay.InNetwork);
        Assert.Equal(["Primary care office visit copay"], copay.Messages);
        Assert.Equal(0.2m, result.Benefits.Single(b => b.Code == "A").Percent);
        Assert.Equal(350m, result.Benefits.Single(b => b.Code == "C").Amount);
    }

    [Fact]
    public void Parses_271_rejection()
    {
        var rejected = Samples.Response271
            .Replace("DTP|346|D8|20260101\nEB|1|IND|30|HM|DEMO PPO GOLD\nEB|B|IND|98|HM||27|25|||||Y\nMSG|Primary care office visit copay\nEB|C|IND|30|HM||29|350|||||Y\nEB|A|IND|30|HM||27||0.2||||Y\nSE|16|0001",
                     "AAA|N||75|C\nSE|9|0001");
        var result = Eligibility271.Parse(X12Parser.Parse(rejected));

        Assert.False(result.IsActive);
        var r = Assert.Single(result.Rejections);
        Assert.Equal("75", r.ReasonCode);
        Assert.Equal("Subscriber/insured not found", r.Reason);
    }
}

public class ClaimTests
{
    [Fact]
    public void Builds_valid_837P()
    {
        var x12 = Claim837P.Build([Samples.Claim("PCN1"), Samples.Claim("PCN2")], Samples.Envelope(), "BATCH1");
        var doc = X12Parser.Parse(x12);
        var tx = Assert.Single(doc.Transactions);

        Assert.True(X12Validator.Validate(doc).IsValid);
        Assert.Equal(2, tx.Segments.Count(s => s.Id == "CLM"));
        var clm = tx.Segments.First(s => s.Id == "CLM");
        Assert.Equal("165", clm[2]);
        Assert.Equal("11:B:1", clm[5]);
        Assert.Equal("ABK:J069*ABF:R059", string.Join('*', tx.Segments.First(s => s.Id == "HI").ToString().TrimEnd('~').Split('*').Skip(1)));
        Assert.Equal("HC:99213:25", tx.Segments.First(s => s.Id == "SV1")[1]);
        // Both claims share one billing provider loop.
        Assert.Single(tx.Segments, s => s.Id == "NM1" && s[1] == "85");
    }

    [Fact]
    public void Rejects_claim_with_invalid_npi_and_pointers()
    {
        var bad = Samples.Claim() with
        {
            BillingProvider = Samples.Claim().BillingProvider with { Npi = "1234567890" },
            Lines = [new ServiceLine("99213", 100m, 1, new DateOnly(2026, 3, 10), [5])],
        };

        var errors = bad.Validate();
        Assert.Contains(errors, e => e.Contains("NPI"));
        Assert.Contains(errors, e => e.Contains("pointers"));
        Assert.Throws<ArgumentException>(() => Claim837P.Build([bad], Samples.Envelope(), "B"));
    }

    [Theory]
    [InlineData("1234567893", true)]
    [InlineData("1234567890", false)]
    [InlineData("123456789", false)]
    [InlineData("12345678AB", false)]
    public void Npi_check_digit(string npi, bool valid) => Assert.Equal(valid, Npi.IsValid(npi));
}

public class ValidationAndAckTests
{
    [Fact]
    public void Detects_tampered_totals_and_counts()
    {
        var x12 = Claim837P.Build([Samples.Claim()], Samples.Envelope(), "B")
            .Replace("CLM*PCN0001*165", "CLM*PCN0001*999")
            .Replace("GE*1*42", "GE*2*42");
        var result = X12Validator.Validate(X12Parser.Parse(x12));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "CLM02_BALANCE");
        Assert.Contains(result.Issues, i => i.Code == "GE01_COUNT");
    }

    [Fact]
    public void Detects_wrong_segment_count()
    {
        var x12 = Eligibility270.Build(Samples.Inquiry(), Samples.Envelope()).Replace("SE*13*", "SE*12*");
        var issue = Assert.Single(X12Validator.Validate(X12Parser.Parse(x12)).Issues);
        Assert.Equal("SE01_COUNT", issue.Code);
        Assert.Equal(13, issue.TransactionPosition);
    }

    [Fact]
    public void Accepted_999_round_trip()
    {
        var doc = X12Parser.Parse(Claim837P.Build([Samples.Claim()], Samples.Envelope(77), "B"));
        var ack = Ack999.Build(doc, X12Validator.Validate(doc), Samples.Envelope(1));

        var ackDoc = X12Parser.Parse(ack);
        Assert.True(X12Validator.Validate(ackDoc).IsValid);
        var group = Assert.Single(Ack999.Parse(ackDoc));
        Assert.Equal("77", group.GroupControlNumber);
        Assert.Equal(AckStatus.Accepted, group.Status);
        Assert.Equal(AckStatus.Accepted, Assert.Single(group.Transactions).Status);
    }

    [Fact]
    public void Rejected_999_points_to_the_bad_segment_and_element()
    {
        var x12 = Claim837P.Build([Samples.Claim()], Samples.Envelope(), "B").Replace("CLM*PCN0001*165", "CLM*PCN0001*170");
        var doc = X12Parser.Parse(x12);
        var group = Ack999.Parse(X12Parser.Parse(Ack999.Build(doc, X12Validator.Validate(doc), Samples.Envelope(1)))).Single();

        Assert.Equal(AckStatus.Rejected, group.Status);
        var error = Assert.Single(Assert.Single(group.Transactions).Errors);
        Assert.Equal("CLM", error.SegmentId);
        Assert.Equal(doc.Transactions.Single().PositionOf(doc.Transactions.Single().Segments.First(s => s.Id == "CLM")), error.Position);
        Assert.Equal(2, error.ElementPosition);
    }
}
