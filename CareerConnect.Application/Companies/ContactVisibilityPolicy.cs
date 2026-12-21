using System.Text.Json;

namespace CareerConnect.Application.Companies;

public readonly record struct CompanyContactVisibility(bool ShowEmail, bool ShowZalo, bool ShowFacebook, bool ShowZaloOnJobs = false);

public static class ContactVisibilityPolicy
{
    private static readonly CompanyContactVisibility Hidden = new(false, false, false);

    public static CompanyContactVisibility Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Hidden;
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Hidden;
            return new CompanyContactVisibility(
                ReadVisibleFlag(root, "show_email"),
                ReadVisibleFlag(root, "show_zalo"),
                ReadVisibleFlag(root, "show_fb"),
                ReadVisibleFlag(root, "show_zalo_on_jobs"));
        }
        catch (JsonException) { return Hidden; }
    }

    public static string Serialize(CompanyContactVisibility visibility) => JsonSerializer.Serialize(new Dictionary<string, bool>
    {
        ["show_email"] = visibility.ShowEmail,
        ["show_zalo"] = visibility.ShowZalo,
        ["show_fb"] = visibility.ShowFacebook,
        ["show_zalo_on_jobs"] = visibility.ShowZaloOnJobs
    });

    private static bool ReadVisibleFlag(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}
