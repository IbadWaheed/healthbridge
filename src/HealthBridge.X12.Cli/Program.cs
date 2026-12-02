using System.Text.Json;
using System.Text.Json.Serialization;
using HealthBridge.X12;
using HealthBridge.X12.Transactions;
using HealthBridge.X12.Validation;

var json = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

if (args.Length < 2)
{
    Console.WriteLine("""
        x12 - inspect healthcare EDI files

        Usage:
          x12 validate <file>          Check envelopes, counts and claim rules (exit code 1 on errors)
          x12 ack <file> [out.999]     Generate the 999 acknowledgment for a file
          x12 eligibility <file.271>   Show a 271 response as JSON
          x12 segments <file>          List segments with their positions
        """);
    return 2;
}

var (command, path) = (args[0], args[1]);
try
{
    var doc = X12Parser.ParseFile(path);
    switch (command)
    {
        case "validate":
            var result = X12Validator.Validate(doc);
            foreach (var i in result.Issues)
                Console.WriteLine($"{i.Severity,-7} {i.Code,-16} {i.SegmentId}@{i.DocumentPosition}  {i.Message}");
            Console.WriteLine(result.IsValid
                ? $"OK: {doc.Transactions.Count()} transaction(s), {doc.Segments.Count} segments."
                : $"INVALID: {result.Issues.Count(i => i.Severity == IssueSeverity.Error)} error(s).");
            return result.IsValid ? 0 : 1;

        case "ack":
            var isa = doc.Interchanges[0];
            var ack = Ack999.Build(doc, X12Validator.Validate(doc),
                new X12EnvelopeOptions { SenderId = isa.ReceiverId, ReceiverId = isa.SenderId });
            if (args.Length > 2) File.WriteAllText(args[2], ack); else Console.Write(ack);
            return 0;

        case "eligibility":
            Console.WriteLine(JsonSerializer.Serialize(Eligibility271.Parse(doc), json));
            return 0;

        case "segments":
            foreach (var s in doc.Segments) Console.WriteLine($"{s.Position,5}  {s.ToString(doc.Delimiters).TrimEnd(doc.Delimiters.Segment)}");
            return 0;

        default:
            Console.Error.WriteLine($"Unknown command '{command}'.");
            return 2;
    }
}
catch (X12ParseException ex)
{
    Console.Error.WriteLine($"Parse error at segment {ex.SegmentPosition}: {ex.Message}");
    return 1;
}
catch (IOException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
