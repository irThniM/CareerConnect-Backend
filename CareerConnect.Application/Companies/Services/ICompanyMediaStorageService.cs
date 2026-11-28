namespace CareerConnect.Application.Companies.Services;

public sealed record StoredCompanyImage(string SecureUrl, string PublicId);

public interface ICompanyMediaStorageService
{
    Task<StoredCompanyImage> UploadLogoAsync(long companyId, Stream image, CancellationToken cancellationToken = default);
    Task<StoredCompanyImage> UploadMemberAvatarAsync(long memberId, Stream image, CancellationToken cancellationToken = default);
    Task DeleteOwnedLogoAsync(long companyId, string? imageUrl, CancellationToken cancellationToken = default);
    Task DeleteOwnedMemberAvatarAsync(long memberId, string? imageUrl, CancellationToken cancellationToken = default);
}
