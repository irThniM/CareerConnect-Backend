using CareerConnect.Application.Candidates.Services;
using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using Microsoft.Extensions.Configuration;
using System.Text.RegularExpressions;

namespace CareerConnect.Infrastructure.Storage;

public sealed class CloudinaryAvatarStorageService(IConfiguration configuration) : IAvatarStorageService
{
    public async Task<StoredAvatarAsset> UploadAsync(long candidateProfileId, Stream image, CancellationToken cancellationToken = default)
    {
        if (candidateProfileId <= 0) throw new ArgumentOutOfRangeException(nameof(candidateProfileId));
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await image.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > AvatarImageNormalizer.MaxBytes)
                throw new InvalidDataException("Ảnh đại diện cần có dung lượng tối đa 5 MB.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        var normalized = AvatarImageNormalizer.Normalize(buffer.ToArray());
        using var content = new MemoryStream(normalized, writable: false);
        var publicId = $"candidate-avatars/{candidateProfileId}/{Guid.NewGuid():N}";
        var client = CreateClient();
        ImageUploadResult result;
        try
        {
            result = await client.UploadAsync(new ImageUploadParams
            {
                File = new FileDescription("avatar.png", content), PublicId = publicId,
                AssetFolder = "CareerConnect/CandidateAvatars", Overwrite = false, Type = "upload"
            }, cancellationToken);
        }
        catch
        {
            // The upload may have reached Cloudinary even if the response was cancelled.
            // This generated immutable ID has not been handed to any profile writer yet.
            try { await client.DestroyAsync(new DeletionParams(publicId) { ResourceType = ResourceType.Image, Type = "upload", Invalidate = true }); }
            catch { /* Keep the original upload failure; orphan cleanup is best-effort. */ }
            throw;
        }
        if (result.Error is not null || result.SecureUrl is null || result.PublicId != publicId)
            throw new InvalidOperationException("Kho ảnh chưa lưu được ảnh đại diện. Vui lòng thử lại.");
        return new StoredAvatarAsset(result.SecureUrl.ToString(), result.PublicId);
    }

    public async Task DeleteOwnedAsync(long candidateProfileId, string? avatarUrl, CancellationToken cancellationToken = default)
    {
        var publicId = GetOwnedPublicId(configuration["CloudinarySettings:CloudName"], candidateProfileId, avatarUrl);
        if (publicId is null) return;
        cancellationToken.ThrowIfCancellationRequested();
        var result = await CreateClient().DestroyAsync(new DeletionParams(publicId) { ResourceType = ResourceType.Image, Type = "upload", Invalidate = true });
        if (result.Error is not null || result.Result is not ("ok" or "not found"))
            throw new InvalidOperationException("Chưa dọn được ảnh đại diện cũ.");
    }

    public static string? GetOwnedPublicId(string? cloudName, long candidateProfileId, string? avatarUrl)
    {
        if (string.IsNullOrWhiteSpace(cloudName) || candidateProfileId <= 0 || !Uri.TryCreate(avatarUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "res.cloudinary.com" || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        var expected = $"^/{Regex.Escape(cloudName)}/image/upload/v[0-9]+/(?<id>candidate-avatars/{candidateProfileId}/[a-f0-9]{{32}})\\.png$";
        var match = Regex.Match(uri.AbsolutePath, expected, RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["id"].Value : null;
    }

    private Cloudinary CreateClient()
    {
        var cloud = configuration["CloudinarySettings:CloudName"];
        var key = configuration["CloudinarySettings:ApiKey"];
        var secret = configuration["CloudinarySettings:ApiSecret"];
        if (string.IsNullOrWhiteSpace(cloud) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Kho ảnh đại diện chưa được cấu hình.");
        return new Cloudinary(new Account(cloud, key, secret));
    }
}
