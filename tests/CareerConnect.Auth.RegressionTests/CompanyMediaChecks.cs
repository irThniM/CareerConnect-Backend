using System.Security.Claims;
using CareerConnect.Api.Controllers;
using CareerConnect.Infrastructure.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

internal static class CompanyMediaChecks
{
    public static async Task RunAsync()
    {
        const string cloud = "sample-cloud";
        const string companyLogo = "https://res.cloudinary.com/sample-cloud/image/upload/v123/company-logos/17/0123456789abcdef0123456789abcdef.png";
        const string memberAvatar = "https://res.cloudinary.com/sample-cloud/image/upload/v123/recruiter-avatars/29/0123456789abcdef0123456789abcdef.png";
        Check(CloudinaryCompanyMediaStorageService.GetOwnedLogoPublicId(cloud, 17, companyLogo)
                == "company-logos/17/0123456789abcdef0123456789abcdef",
            "Company logo storage accepts only its own company and generated image path.");
        Check(CloudinaryCompanyMediaStorageService.GetOwnedLogoPublicId(cloud, 18, companyLogo) is null
                && CloudinaryCompanyMediaStorageService.GetOwnedLogoPublicId(cloud, 17, memberAvatar) is null
                && CloudinaryCompanyMediaStorageService.GetOwnedLogoPublicId("other-cloud", 17, companyLogo) is null
                && CloudinaryCompanyMediaStorageService.GetOwnedLogoPublicId(cloud, 17, companyLogo + "?x=1") is null,
            "Company logo storage rejects another owner, image namespace, cloud or URL query.");
        Check(CloudinaryCompanyMediaStorageService.GetOwnedMemberAvatarPublicId(cloud, 29, memberAvatar)
                == "recruiter-avatars/29/0123456789abcdef0123456789abcdef"
                && CloudinaryCompanyMediaStorageService.GetOwnedMemberAvatarPublicId(cloud, 30, memberAvatar) is null,
            "Recruiter avatar storage is scoped to the individual company member.");

        using var wide = new SKBitmap(256, 64);
        using (var canvas = new SKCanvas(wide))
        {
            canvas.Clear(SKColors.White);
            using var red = new SKPaint { Color = SKColors.Red };
            using var blue = new SKPaint { Color = SKColors.Blue };
            canvas.DrawRect(0, 0, 32, 64, red);
            canvas.DrawRect(224, 0, 32, 64, blue);
        }
        using var encoded = wide.Encode(SKEncodedImageFormat.Png, 100);
        using var logo = SKBitmap.Decode(AvatarImageNormalizer.NormalizeToFit(encoded.ToArray()))!;
        Check(logo.Width == 256 && logo.Height == 256
                && logo.GetPixel(16, 128).Red > 200 && logo.GetPixel(240, 128).Blue > 200
                && logo.GetPixel(128, 16).Alpha == 0,
            "Wide company logos retain both edges within a transparent square instead of being cropped.");
        try
        {
            _ = AvatarImageNormalizer.NormalizeToFit(new byte[] { 1, 2, 3 });
            throw new InvalidOperationException("Invalid logo bytes were accepted.");
        }
        catch (InvalidDataException)
        {
            Check(true, "Invalid company-logo bytes are rejected before storage.");
        }

        var controller = new CompanyMediaController(null!, null!, NullLogger<CompanyMediaController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("account_type", "Candidate"),
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
        }, "Offline"));
        Check(await controller.DeleteLogo(CancellationToken.None) is ObjectResult { StatusCode: 403 }
                && await controller.DeleteMemberAvatar(CancellationToken.None) is ObjectResult { StatusCode: 403 },
            "Candidate accounts cannot reach company logo or recruiter-avatar data services.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }
}
