using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Encodings.Web;
using Microsoft.Extensions.Configuration;

namespace CareerConnect.Infrastructure.Email;

public interface IPasswordResetEmailSender
{
    bool IsConfigured { get; }
    Task SendAsync(string recipient, Uri link, CancellationToken cancellationToken);
}

public sealed class PasswordResetEmailSender(IConfiguration config, HttpClient client) : IPasswordResetEmailSender
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(config["EmailSettings:ApiKey"])
        && MailAddress.TryCreate(config["EmailSettings:SenderEmail"], out _);

    public async Task SendAsync(string recipient, Uri link, CancellationToken cancellationToken)
    {
        var safeLink = HtmlEncoder.Default.Encode(link.AbsoluteUri);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.brevo.com/v3/smtp/email");
        request.Headers.Add("api-key", config["EmailSettings:ApiKey"]);
        request.Content = JsonContent.Create(new
        {
            sender = new { email = config["EmailSettings:SenderEmail"], name = "CareerConnect" },
            to = new[] { new { email = recipient } },
            subject = "Đặt lại mật khẩu CareerConnect",
            htmlContent = $"""
                <p>CareerConnect nhận được yêu cầu đặt lại mật khẩu cho tài khoản của bạn.</p>
                <p><a href="{safeLink}">Đặt lại mật khẩu</a></p>
                <p>Liên kết dùng một lần và hết hạn sau 20 phút. Nếu bạn không gửi yêu cầu này, hãy bỏ qua email.</p>
                """
        });
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
