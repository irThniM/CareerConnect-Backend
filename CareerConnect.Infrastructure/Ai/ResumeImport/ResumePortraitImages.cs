using SkiaSharp;

namespace CareerConnect.Infrastructure.Ai.ResumeImport;

public static class ResumePortraitImages
{
    public const int MaximumDecodedPixels = 20_000_000;

    public static byte[] Normalize(byte[] input, int maximumEdge)
    {
        using var bitmap = Decode(input);
        return EncodeBounded(bitmap, Math.Clamp(maximumEdge, 800, 2200));
    }

    internal static byte[] EncodeBounded(SKBitmap bitmap, int maximumEdge)
    {
        var scale = Math.Min(1d, maximumEdge / (double)Math.Max(bitmap.Width, bitmap.Height));
        if (scale == 1)
        {
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
        using var resized = bitmap.Resize(new SKImageInfo(Math.Max(1, (int)Math.Round(bitmap.Width * scale)),
            Math.Max(1, (int)Math.Round(bitmap.Height * scale))), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
            ?? throw new InvalidDataException("Không thu nhỏ được ảnh trong CV.");
        using var encoded = resized.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    public static SKBitmap Decode(byte[] input)
    {
        if (input.Length == 0 || input.Length > 12 * 1024 * 1024)
            throw new InvalidDataException("Ảnh CV vượt giới hạn xử lý.");
        using var data = SKData.CreateCopy(input);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Ảnh trong CV không hợp lệ.");
        if (codec.Info.Width < 1 || codec.Info.Height < 1
            || (long)codec.Info.Width * codec.Info.Height > MaximumDecodedPixels)
            throw new InvalidDataException("Kích thước ảnh CV quá lớn.");
        return SKBitmap.Decode(input) ?? throw new InvalidDataException("Không giải mã được ảnh CV.");
    }

    internal static bool IsNearlyBlank(SKBitmap bitmap)
    {
        var nonWhite = 0;
        var samples = 0;
        var step = Math.Max(1, Math.Min(bitmap.Width, bitmap.Height) / 250);
        for (var y = 0; y < bitmap.Height; y += step)
        for (var x = 0; x < bitmap.Width; x += step)
        {
            var pixel = bitmap.GetPixel(x, y);
            samples++;
            if (pixel.Alpha > 20 && (pixel.Red < 240 || pixel.Green < 240 || pixel.Blue < 240)) nonWhite++;
        }
        return samples == 0 || nonWhite / (double)samples < 0.0025;
    }
}
