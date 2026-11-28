using System.Diagnostics;
using System.Text.Json;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using SkiaSharp;

internal static class AvatarCloudinarySmoke
{
    // Explicit manual integration check: upload a synthetic image and always remove it.
    // Never runs from the offline suite; never touches a real candidate or database.
    public static async Task RunAsync(string apiDirectory, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var configuration = new ConfigurationBuilder().SetBasePath(Path.GetFullPath(apiDirectory))
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables().Build();
        const long testProfile = 1149000001;
        var storage = new CloudinaryAvatarStorageService(configuration);
        using var bitmap = new SKBitmap(96, 96);
        bitmap.Erase(SKColors.SteelBlue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var source = new MemoryStream(png.ToArray(), writable: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        StoredAvatarAsset? asset = null;
        var uploaded = false;
        var downloaded = false;
        var removed = false;
        var watch = Stopwatch.StartNew();
        try
        {
            asset = await storage.UploadAsync(testProfile, source, deadline.Token);
            uploaded = true;
            if (CloudinaryAvatarStorageService.GetOwnedPublicId(configuration["CloudinarySettings:CloudName"],
                    testProfile, asset.SecureUrl) != asset.PublicId)
                throw new InvalidOperationException("Uploaded test image did not match the managed avatar namespace.");
            using var http = new HttpClient();
            using var response = await http.GetAsync(asset.SecureUrl, deadline.Token);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
            downloaded = bytes.Length > 0 && response.Content.Headers.ContentType?.MediaType == "image/png";
            if (!downloaded) throw new InvalidOperationException("Uploaded test image could not be served as PNG.");
        }
        finally
        {
            if (asset is not null)
            {
                await storage.DeleteOwnedAsync(testProfile, asset.SecureUrl, CancellationToken.None);
                removed = true;
            }
            watch.Stop();
            var report = JsonSerializer.Serialize(new
            {
                SyntheticImageUploaded = uploaded,
                ImageDelivered = downloaded,
                SyntheticImageDeleted = removed,
                ElapsedSeconds = Math.Round(watch.Elapsed.TotalSeconds, 2),
                DatabaseTouched = false
            }, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "cloudinary-avatar-smoke.json"), report);
            Console.WriteLine(report);
        }
    }
}
