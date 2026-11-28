using CareerConnect.Application.Companies.Services;
using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using Microsoft.Extensions.Configuration;
using System.Text.RegularExpressions;

namespace CareerConnect.Infrastructure.Storage;

public sealed class CloudinaryCompanyMediaStorageService(IConfiguration configuration) : ICompanyMediaStorageService
{
    private const string LogoScope = "company-logos";
    private const string MemberScope = "recruiter-avatars";

    public Task<StoredCompanyImage> UploadLogoAsync(long companyId, Stream image, CancellationToken cancellationToken = default)
        => UploadAsync(LogoScope, "CareerConnect/CompanyLogos", companyId, image, cancellationToken);

    public Task<StoredCompanyImage> UploadMemberAvatarAsync(long memberId, Stream image, CancellationToken cancellationToken = default)
        => UploadAsync(MemberScope, "CareerConnect/RecruiterAvatars", memberId, image, cancellationToken);

    public Task DeleteOwnedLogoAsync(long companyId, string? imageUrl, CancellationToken cancellationToken = default)
        => DeleteOwnedAsync(LogoScope, companyId, imageUrl, cancellationToken);

    public Task DeleteOwnedMemberAvatarAsync(long memberId, string? imageUrl, CancellationToken cancellationToken = default)
        => DeleteOwnedAsync(MemberScope, memberId, imageUrl, cancellationToken);

    public static string? GetOwnedLogoPublicId(string? cloudName, long companyId, string? imageUrl)
        => GetOwnedPublicId(cloudName, LogoScope, companyId, imageUrl);

    public static string? GetOwnedMemberAvatarPublicId(string? cloudName, long memberId, string? imageUrl)
        => GetOwnedPublicId(cloudName, MemberScope, memberId, imageUrl);

    private async Task<StoredCompanyImage> UploadAsync(
        string scope, string assetFolder, long ownerId, Stream image, CancellationToken cancellationToken)
    {
        if (ownerId <= 0) throw new ArgumentOutOfRangeException(nameof(ownerId));
        ArgumentNullException.ThrowIfNull(image);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await image.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > AvatarImageNormalizer.MaxBytes)
                throw new InvalidDataException("Ảnh cần có dung lượng tối đa 5 MB.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        var normalized = scope == LogoScope
            ? AvatarImageNormalizer.NormalizeToFit(buffer.ToArray())
            : AvatarImageNormalizer.Normalize(buffer.ToArray());
        using var content = new MemoryStream(normalized, writable: false);
        var publicId = $"{scope}/{ownerId}/{Guid.NewGuid():N}";
        var client = CreateClient();
        ImageUploadResult result;
        try
        {
            result = await client.UploadAsync(new ImageUploadParams
            {
                File = new FileDescription("image.png", content),
                PublicId = publicId,
                AssetFolder = assetFolder,
                Overwrite = false,
                Type = "upload"
            }, cancellationToken);
        }
        catch
        {
            // The request may have reached Cloudinary despite a failed response.
            await TryDeleteGeneratedAsync(client, publicId);
            throw;
        }
        if (result.Error is not null || result.SecureUrl is null || result.PublicId != publicId)
        {
            await TryDeleteGeneratedAsync(client, publicId);
            throw new InvalidOperationException("Kho ảnh chưa lưu được hình. Vui lòng thử lại.");
        }
        return new StoredCompanyImage(result.SecureUrl.ToString(), result.PublicId);
    }

    private async Task DeleteOwnedAsync(string scope, long ownerId, string? imageUrl, CancellationToken cancellationToken)
    {
        var publicId = GetOwnedPublicId(configuration["CloudinarySettings:CloudName"], scope, ownerId, imageUrl);
        if (publicId is null) return;
        cancellationToken.ThrowIfCancellationRequested();
        var result = await CreateClient().DestroyAsync(new DeletionParams(publicId)
        {
            ResourceType = ResourceType.Image,
            Type = "upload",
            Invalidate = true
        });
        if (result.Error is not null || result.Result is not ("ok" or "not found"))
            throw new InvalidOperationException("Chưa dọn được ảnh cũ.");
    }

    private static string? GetOwnedPublicId(string? cloudName, string scope, long ownerId, string? imageUrl)
    {
        if (string.IsNullOrWhiteSpace(cloudName) || ownerId <= 0
            || !Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "res.cloudinary.com" || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            return null;
        var expected = $"^/{Regex.Escape(cloudName)}/image/upload/v[0-9]+/(?<id>{scope}/{ownerId}/[a-f0-9]{{32}})\\.png$";
        var match = Regex.Match(uri.AbsolutePath, expected, RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["id"].Value : null;
    }

    private Cloudinary CreateClient()
    {
        var cloud = configuration["CloudinarySettings:CloudName"];
        var key = configuration["CloudinarySettings:ApiKey"];
        var secret = configuration["CloudinarySettings:ApiSecret"];
        if (string.IsNullOrWhiteSpace(cloud) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Kho ảnh chưa được cấu hình.");
        return new Cloudinary(new Account(cloud, key, secret));
    }

    private static async Task TryDeleteGeneratedAsync(Cloudinary client, string publicId)
    {
        try
        {
            await client.DestroyAsync(new DeletionParams(publicId)
            {
                ResourceType = ResourceType.Image,
                Type = "upload",
                Invalidate = true
            });
        }
        catch
        {
            // Preserve the original upload error; orphan cleanup is best effort.
        }
    }
}
