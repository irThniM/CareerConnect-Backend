using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using System.Runtime.InteropServices;

namespace CareerConnect.Infrastructure.Ai.ResumeImport;

/// <summary>FaceCount -1 means the local detector/image is unavailable, not "no portrait".</summary>
public sealed record ResumeFaceLocation(int FaceCount, byte[]? PortraitImageBytes);

/// <summary>
/// Local YuNet face location only; no identity recognition, network or model downloads.
/// A single confident face produces a bounded square head/shoulders preview. Multiple faces
/// never select an arbitrary person. Crop coordinates always come from the detected image.
/// </summary>
public sealed class ResumeFaceLocator
{
    private const string ModelFile = "face_detection_yunet_2026may.onnx";
    private const float ScoreThreshold = .88f;
    private const float NmsThreshold = .3f;
    private static readonly Lazy<InferenceSession?> SharedSession = new(CreateSession, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly SemaphoreSlim InferenceGate = new(1, 1);

    public ResumeFaceLocation Locate(byte[] normalizedImage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(normalizedImage);
        cancellationToken.ThrowIfCancellationRequested();
        if (normalizedImage.Length is 0 or > 20 * 1024 * 1024) return new(-1, null);
        try
        {
            using var data = SKData.CreateCopy(normalizedImage);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.Info.Width < 32 || codec.Info.Height < 32
                || codec.Info.Width > 8192 || codec.Info.Height > 8192
                || (long)codec.Info.Width * codec.Info.Height > 25_000_000) return new(-1, null);
            using var original = SKBitmap.Decode(codec);
            if (original is null) return new(-1, null);
            var session = SharedSession.Value;
            if (session is null) return new(-1, null);
            InferenceGate.Wait(cancellationToken);
            try
            {
                var faces = Detect(session, original, 1024, cancellationToken);
                // Tight portrait photos can contain faces larger than YuNet's training range.
                // Only retry at a smaller scale when the first pass found no confident faces.
                if (faces.Count == 0) faces = Detect(session, original, 320, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return faces.Count == 1 ? new(1, CropPortrait(original, faces[0])) : new(faces.Count, null);
            }
            finally { InferenceGate.Release(); }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is OnnxRuntimeException or IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            return new(-1, null);
        }
    }

    private static InferenceSession? CreateSession()
    {
        try
        {
            var modelPath = Path.Combine(AppContext.BaseDirectory, "Models", "YuNet", ModelFile);
            if (!File.Exists(modelPath)) return null;
            using var options = new SessionOptions
            {
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                InterOpNumThreads = 1,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 2)
            };
            return new InferenceSession(modelPath, options);
        }
        catch (Exception exception) when (exception is OnnxRuntimeException or IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            return null;
        }
    }

    private sealed record Face(float X, float Y, float Width, float Height, float Score);

    private static List<Face> Detect(InferenceSession session, SKBitmap original, int maxEdge, CancellationToken cancellationToken)
    {
        var scale = Math.Min(1f, (float)maxEdge / Math.Max(original.Width, original.Height));
        var width = Math.Max(1, (int)Math.Round(original.Width * scale));
        var height = Math.Max(1, (int)Math.Round(original.Height * scale));
        var paddedWidth = (width + 31) / 32 * 32;
        var paddedHeight = (height + 31) / 32 * 32;
        using var resized = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(resized))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(original, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        }
        using var pixels = resized.PeekPixels();
        var bytes = new byte[pixels.RowBytes * height];
        Marshal.Copy(pixels.GetPixels(), bytes, 0, bytes.Length);
        var input = new DenseTensor<float>(new[] { 1, 3, paddedHeight, paddedWidth });
        var tensor = input.Buffer.Span;
        var plane = paddedWidth * paddedHeight;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var offset = y * pixels.RowBytes + x * 4;
                var target = y * paddedWidth + x;
                // OpenCV FaceDetectorYN uses blobFromImage without swapRB, mean or scaling:
                // channels are planar BGR floats in the original 0..255 range.
                tensor[target] = bytes[offset];
                tensor[plane + target] = bytes[offset + 1];
                tensor[plane * 2 + target] = bytes[offset + 2];
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.Single(), input) });
        cancellationToken.ThrowIfCancellationRequested();
        var output = results.ToDictionary(item => item.Name, item => item.AsTensor<float>().ToArray(), StringComparer.Ordinal);
        var candidates = new List<Face>();
        foreach (var stride in new[] { 8, 16, 32 })
        {
            if (!output.TryGetValue($"cls_{stride}", out var cls) || !output.TryGetValue($"obj_{stride}", out var obj)
                || !output.TryGetValue($"bbox_{stride}", out var boxes) || !output.TryGetValue($"kps_{stride}", out var points))
                throw new InvalidDataException("Unexpected YuNet output names.");
            var cols = paddedWidth / stride;
            var rows = paddedHeight / stride;
            if (cls.Length != rows * cols || obj.Length != cls.Length || boxes.Length != cls.Length * 4 || points.Length != cls.Length * 10)
                throw new InvalidDataException("Unexpected YuNet output shape.");
            for (var row = 0; row < rows; row++)
            for (var column = 0; column < cols; column++)
            {
                var index = row * cols + column;
                var score = MathF.Sqrt(Math.Clamp(cls[index], 0, 1) * Math.Clamp(obj[index], 0, 1));
                if (!float.IsFinite(score) || score < ScoreThreshold) continue;
                var centerX = (column + boxes[index * 4]) * stride;
                var centerY = (row + boxes[index * 4 + 1]) * stride;
                var boxWidth = MathF.Exp(boxes[index * 4 + 2]) * stride;
                var boxHeight = MathF.Exp(boxes[index * 4 + 3]) * stride;
                if (!float.IsFinite(centerX + centerY + boxWidth + boxHeight) || boxWidth < 10 || boxHeight < 10
                    || boxWidth / scale < 24 || boxHeight / scale < 24 || boxWidth / boxHeight is < .5f or > 1.8f
                    || centerX < 0 || centerX >= width || centerY < 0 || centerY >= height) continue;
                var x = centerX - boxWidth / 2;
                var y = centerY - boxHeight / 2;
                if (!ValidLandmarks(points, index, column, row, stride, x, y, boxWidth, boxHeight)) continue;
                candidates.Add(new Face(x / scale, y / scale, boxWidth / scale, boxHeight / scale, score));
            }
        }
        var kept = new List<Face>();
        foreach (var face in candidates.OrderByDescending(item => item.Score).Take(5000))
            if (kept.All(existing => IntersectionOverUnion(existing, face) <= NmsThreshold)) kept.Add(face);
        return kept;
    }

    private static bool ValidLandmarks(float[] points, int index, int column, int row, int stride, float x, float y, float width, float height)
    {
        Span<float> landmarks = stackalloc float[10];
        for (var point = 0; point < 5; point++)
        {
            var px = (points[index * 10 + point * 2] + column) * stride;
            var py = (points[index * 10 + point * 2 + 1] + row) * stride;
            if (!float.IsFinite(px + py) || px < x - width * .15f || px > x + width * 1.15f
                || py < y - height * .15f || py > y + height * 1.15f) return false;
            landmarks[point * 2] = px;
            landmarks[point * 2 + 1] = py;
        }
        var eyeDistance = MathF.Sqrt(MathF.Pow(landmarks[0] - landmarks[2], 2) + MathF.Pow(landmarks[1] - landmarks[3], 2));
        var eyesY = (landmarks[1] + landmarks[3]) / 2;
        var mouthY = (landmarks[7] + landmarks[9]) / 2;
        return eyeDistance >= width * .1f && eyeDistance <= width * .9f && mouthY > eyesY + height * .1f
            && landmarks[5] >= eyesY - height * .1f && landmarks[5] <= mouthY + height * .1f;
    }

    private static float IntersectionOverUnion(Face first, Face second)
    {
        var width = Math.Max(0, Math.Min(first.X + first.Width, second.X + second.Width) - Math.Max(first.X, second.X));
        var height = Math.Max(0, Math.Min(first.Y + first.Height, second.Y + second.Height) - Math.Max(first.Y, second.Y));
        var intersection = width * height;
        return intersection / Math.Max(1, first.Width * first.Height + second.Width * second.Height - intersection);
    }

    private static byte[] CropPortrait(SKBitmap image, Face face)
    {
        var side = Math.Min(Math.Min(image.Width, image.Height), Math.Max(face.Width * 2.2f, face.Height * 2.15f));
        var left = Math.Clamp(face.X + face.Width / 2 - side / 2, 0, image.Width - side);
        var top = Math.Clamp(face.Y + face.Height * .58f - side / 2, 0, image.Height - side);
        var size = Math.Min(640, (int)Math.Ceiling(side));
        using var output = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(output))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(image, new SKRect(left, top, left + side, top + side), new SKRect(0, 0, size, size),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        }
        using var encoded = output.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}
