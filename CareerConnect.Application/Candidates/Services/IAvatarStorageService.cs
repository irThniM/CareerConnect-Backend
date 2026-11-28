namespace CareerConnect.Application.Candidates.Services;

public sealed record StoredAvatarAsset(string SecureUrl, string PublicId);

public interface IAvatarStorageService
{
    Task<StoredAvatarAsset> UploadAsync(long candidateProfileId, Stream image, CancellationToken cancellationToken = default);
    /// <summary>Deletes only an image belonging to this profile and this application's avatar namespace.</summary>
    Task DeleteOwnedAsync(long candidateProfileId, string? avatarUrl, CancellationToken cancellationToken = default);
}
