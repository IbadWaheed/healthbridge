using HealthBridge.X12;
using HealthBridge.X12.Transactions;

namespace HealthBridge.X12.Tests;

/// <summary>Synthetic test data. None of it refers to real people, providers or payers.</summary>
internal static class Samples
{
    public static readonly DateTime Now = new(2026, 3, 15, 9, 30, 0, DateTimeKind.Utc);

    public static X12EnvelopeOptions Envelope(int control = 42) => new()
    {
        SenderId = "SENDER01", ReceiverId = "RECEIVER01", InterchangeControlNumber = control,
        GroupControlNumber = control, Timestamp = Now,
    };

    public static EligibilityInquiry Inquiry() => new()
    {
        Payer = new Party("DEMO HEALTH PLAN", "60054"),
        Provider = new Party("DEMO FAMILY CLINIC", "1234567893"),
        Subscriber = new Person("JANE", "SAMPLE", new DateOnly(1985, 4, 12), "F", "W100200300"),
        TraceNumber = "TRACE0001",
        ServiceDate = new DateOnly(2026, 3, 15),
    };

    public static ProfessionalClaim Claim(string pcn = "PCN0001", decimal secondCharge = 40m) => new()
    {
        PatientControlNumber = pcn,
        Submitter = new Party("DEMO SUBMITTER", "SENDER01"),
        SubmitterContactName = "EDI DESK",
        SubmitterPhone = "5555550100",
        Receiver = new Party("DEMO CLEARINGHOUSE", "RECEIVER01"),
        BillingProvider = new BillingProvider("DEMO FAMILY CLINIC", "1234567893", "123456789",
            new Address("1 Health Way", "Austin", "TX", "78701")),
        Subscriber = new Person("JANE", "SAMPLE", new DateOnly(1985, 4, 12), "F", "W100200300"),
        SubscriberAddress = new Address("100 Main St", "Austin", "TX", "78701"),
        Payer = new Party("DEMO HEALTH PLAN", "60054"),
        DiagnosisCodes = ["J06.9", "R05.9"],
        Lines =
        [
            new ServiceLine("99213", 125m, 1, new DateOnly(2026, 3, 10), [1, 2], ["25"]),
            new ServiceLine("87880", secondCharge, 1, new DateOnly(2026, 3, 10), [1]),
        ],
    };

    // A compact 271 using '|' separators and newline-terminated segments, to prove delimiter detection.
    public const string Response271 =
        "ISA|00|          |00|          |ZZ|RECEIVER01     |ZZ|SENDER01       |260315|0930|^|00501|000000007|0|T|>\n" +
        "GS|HB|RECEIVER01|SENDER01|20260315|0930|7|X|005010X279A1\n" +
        "ST|271|0001|005010X279A1\n" +
        "BHT|0022|11|TRACE0001|20260315|0930\n" +
        "HL|1||20|1\n" +
        "NM1|PR|2|DEMO HEALTH PLAN|||||PI|60054\n" +
        "HL|2|1|21|1\n" +
        "NM1|1P|2|DEMO FAMILY CLINIC|||||XX|1234567893\n" +
        "HL|3|2|22|0\n" +
        "TRN|2|TRACE0001|9000000001\n" +
        "NM1|IL|1|SAMPLE|JANE||||MI|W100200300\n" +
        "DTP|346|D8|20260101\n" +
        "EB|1|IND|30|HM|DEMO PPO GOLD\n" +
        "EB|B|IND|98|HM||27|25|||||Y\n" +
        "MSG|Primary care office visit copay\n" +
        "EB|C|IND|30|HM||29|350|||||Y\n" +
        "EB|A|IND|30|HM||27||0.2||||Y\n" +
        "SE|16|0001\n" +
        "GE|1|7\n" +
        "IEA|1|000000007\n";
}
