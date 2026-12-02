namespace HealthBridge.X12;

/// <summary>
/// National Provider Identifier check. The 10th digit is a Luhn check digit computed over the
/// first nine digits prefixed with the card-issuer constant 80840.
/// </summary>
public static class Npi
{
    public static bool IsValid(string? npi)
    {
        if (npi is null || npi.Length != 10 || !npi.All(char.IsAsciiDigit)) return false;
        return CheckDigit(npi[..9]) == npi[9] - '0';
    }

    public static int CheckDigit(string firstNine)
    {
        var sum = 24; // Luhn contribution of the constant prefix "80840".
        for (var i = 0; i < 9; i++)
        {
            var d = firstNine[8 - i] - '0';
            if (i % 2 == 0) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return (10 - sum % 10) % 10;
    }
}
