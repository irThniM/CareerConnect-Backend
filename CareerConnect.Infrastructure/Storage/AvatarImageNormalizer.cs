using SkiaSharp;

namespace CareerConnect.Infrastructure.Storage;

public static class AvatarImageNormalizer
{
    public const long MaxBytes = 5 * 1024 * 1024;
    public const int MaxDimension = 8192;
    public const long MaxPixels = 25_000_000;

    /// <summary>Decode bounded JPEG/PNG/WebP, strip metadata and emit a 512px-or-smaller square PNG.</summary>
    public static byte[] Normalize(byte[] bytes) => NormalizeCore(bytes, contain: false);

    /// <summary>Keep the complete mark visible when normalizing a wide or tall company logo.</summary>
    public static byte[] NormalizeToFit(byte[] bytes) => NormalizeCore(bytes, contain: true);

    private static byte[] NormalizeCore(byte[] bytes, bool contain)
    {
        if (bytes.Length == 0 || bytes.LongLength > MaxBytes)
            throw new InvalidDataException("Ảnh đại diện cần có dung lượng tối đa 5 MB.");
        var png = bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var jpeg = bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff;
        var webp = bytes.Length >= 12 && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF"
            && System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP";
        if (!png && !jpeg && !webp) throw new InvalidDataException("Chỉ hỗ trợ ảnh PNG, JPG hoặc WebP hợp lệ.");

        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Không đọc được ảnh đại diện.");
        var info = codec.Info;
        if (info.Width < 32 || info.Height < 32 || info.Width > MaxDimension || info.Height > MaxDimension
            || (long)info.Width * info.Height > MaxPixels)
            throw new InvalidDataException("Ảnh cần có cạnh từ 32 đến 8192 pixel và tối đa 25 triệu pixel.");
        using var decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Nội dung ảnh bị hỏng.");
        using var oriented = ApplyOrientation(decoded, codec.EncodedOrigin);
        var side = Math.Min(oriented.Width, oriented.Height);
        var size = contain ? Math.Min(512, Math.Max(oriented.Width, oriented.Height)) : Math.Min(512, side);
        using var output = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(output))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.Clear(SKColors.Transparent);
            if (contain)
            {
                var scale = (float)size / Math.Max(oriented.Width, oriented.Height);
                var width = oriented.Width * scale;
                var height = oriented.Height * scale;
                var left = (size - width) / 2f;
                var top = (size - height) / 2f;
                canvas.DrawBitmap(oriented, new SKRect(0, 0, oriented.Width, oriented.Height),
                    new SKRect(left, top, left + width, top + height),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), paint);
            }
            else
            {
                var left = (oriented.Width - side) / 2f;
                var top = (oriented.Height - side) / 2f;
                canvas.DrawBitmap(oriented, new SKRect(left, top, left + side, top + side), new SKRect(0, 0, size, size),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), paint);
            }
        }
        using var encoded = output.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static SKBitmap ApplyOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var output = new SKBitmap(swap ? source.Height : source.Width, swap ? source.Width : source.Height);
        using var canvas = new SKCanvas(output);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: canvas.Translate(source.Width, 0); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomRight: canvas.Translate(source.Width, source.Height); canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.BottomLeft: canvas.Translate(0, source.Height); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.RightTop: canvas.Translate(source.Height, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.Translate(source.Height, source.Width); canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.LeftBottom: canvas.Translate(0, source.Width); canvas.RotateDegrees(270); break;
        }
        canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        return output;
    }
}
