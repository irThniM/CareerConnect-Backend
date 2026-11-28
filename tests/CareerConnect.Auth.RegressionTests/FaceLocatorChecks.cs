using CareerConnect.Infrastructure.Ai.ResumeImport;
using Microsoft.ML.OnnxRuntime;
using SkiaSharp;
using System.Diagnostics;
using System.Text.Json;

internal static class FaceLocatorChecks
{
    public static Task RunAsync()
    {
        var locator = new ResumeFaceLocator();
        using var blank = new SKBitmap(900, 1200);
        using (var canvas = new SKCanvas(blank)) canvas.Clear(SKColors.White);
        using var png = blank.Encode(SKEncodedImageFormat.Png, 100);
        var result = locator.Locate(png.ToArray());
        Check(result.FaceCount == 0 && result.PortraitImageBytes is null,
            "Bundled CPU face detector finds no portrait on a blank CV page and does not invent an avatar.");
        Check(locator.Locate(new byte[] { 1, 2, 3 }).FaceCount == -1,
            "Malformed image data returns unavailable without changing an avatar.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { locator.Locate(png.ToArray(), cancelled.Token); }
        catch (OperationCanceledException) { Check(true, "Cancelled face location does not start native inference."); return Task.CompletedTask; }
        throw new InvalidOperationException("FAIL: Cancelled face location must stop.");
    }

    /// <summary>Opt-in smoke with a caller-supplied image; no personal-image fixture is committed.</summary>
    public static async Task RunSmokeAsync(string imagePath, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var imageBytes = await File.ReadAllBytesAsync(imagePath);
        var watch = Stopwatch.StartNew();
        var locator = new ResumeFaceLocator();
        var single = locator.Locate(imageBytes);
        watch.Stop();
        Check(single.FaceCount == 1 && single.PortraitImageBytes is { Length: > 0 },
            "Actual supplied CV/portrait image produces one portrait without sample-specific coordinates.");
        await File.WriteAllBytesAsync(Path.Combine(outputDirectory, "yunet-portrait.png"), single.PortraitImageBytes!);
        using var original = SKBitmap.Decode(imageBytes) ?? throw new InvalidDataException("Invalid smoke image.");
        var factor = Math.Min(1f, 1200f / Math.Max(original.Width, original.Height));
        var width = Math.Max(1, (int)(original.Width * factor));
        var height = Math.Max(1, (int)(original.Height * factor));
        using var group = new SKBitmap(width * 2 + 64, height + 32);
        using (var canvas = new SKCanvas(group))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(original, new SKRect(0, 16, width, height + 16), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            canvas.DrawBitmap(original, new SKRect(width + 64, 16, width * 2 + 64, height + 16), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        }
        using var groupPng = group.Encode(SKEncodedImageFormat.Png, 100);
        var groupResult = locator.Locate(groupPng.ToArray());
        Check(groupResult.FaceCount >= 2 && groupResult.PortraitImageBytes is null,
            "Two portrait copies are treated as multiple faces and do not choose an arbitrary avatar.");
        var modelPath = Path.Combine(AppContext.BaseDirectory, "Models", "YuNet", "face_detection_yunet_2026may.onnx");
        using var metadata = new InferenceSession(modelPath);
        var dimensions = metadata.InputMetadata.Values.Single().Dimensions;
        Check(dimensions.Length == 4 && dimensions[1] == 3 && dimensions[2] < 0 && dimensions[3] < 0,
            "Bundled official model exposes dynamic NCHW spatial dimensions for bounded CV page inputs.");
        var report = new
        {
            seconds = Math.Round(watch.Elapsed.TotalSeconds, 3), singleFaces = single.FaceCount, groupFaces = groupResult.FaceCount,
            portraitBytes = single.PortraitImageBytes!.Length,
            inputMetadata = metadata.InputMetadata.ToDictionary(item => item.Key, item => item.Value.Dimensions),
            outputNames = metadata.OutputMetadata.Keys.ToArray()
        };
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "yunet-smoke.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(report));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
