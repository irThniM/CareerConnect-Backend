using CareerConnect.Application.Companies;

internal static class CompanyContactVisibilityChecks
{
    public static void Run()
    {
        var legacyDefault = ContactVisibilityPolicy.Parse("{\"show_email\":true,\"show_zalo\":true,\"show_fb\":false}");
        Check(legacyDefault is { ShowEmail: true, ShowZalo: true, ShowFacebook: false },
            "Existing member contact visibility keeps its explicit legacy flags.");

        var hidden = ContactVisibilityPolicy.Parse("{broken json");
        Check(hidden is { ShowEmail: false, ShowZalo: false, ShowFacebook: false }
            && ContactVisibilityPolicy.Parse(null) == hidden,
            "Missing or malformed visibility settings cannot expose recruiter contact data.");

        var partial = ContactVisibilityPolicy.Parse("{\"show_email\":true,\"show_zalo\":\"true\"}");
        Check(partial is { ShowEmail: true, ShowZalo: false, ShowFacebook: false },
            "Only explicit JSON true flags make recruiter contact channels visible.");

        var expected = new CompanyContactVisibility(false, true, true);
        var encoded = ContactVisibilityPolicy.Serialize(expected);
        Check(ContactVisibilityPolicy.Parse(encoded) == expected
            && encoded.Contains("show_email", StringComparison.Ordinal)
            && encoded.Contains("show_zalo", StringComparison.Ordinal)
            && encoded.Contains("show_fb", StringComparison.Ordinal),
            "Saving contact settings preserves the existing storage keys and round-trips all flags.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }
}
