using System.Net;
using System.Net.Http.Headers;
using CareerConnect.Application.Companies;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static partial class DefenseDemoChecks
{
    private static async Task CheckRecruitmentChatAsync(HttpClient http, IServiceProvider services, long jobId,
        string candidate, string otherCandidate, string employer)
    {
        const string prefix = "api/recruitment-chat";
        var jobPath = $"{prefix}/jobs/{jobId}";
        var initial = await SendAsync(http, HttpMethod.Get, jobPath, candidate);
        Check(initial.GetProperty("conversationId").ValueKind == System.Text.Json.JsonValueKind.Null
            && initial.GetProperty("zaloNumber").ValueKind == System.Text.Json.JsonValueKind.Null,
            "Opening a job chat does not create a conversation or expose a private Zalo number.");
        await SendAsync(http, HttpMethod.Get, jobPath, expected: HttpStatusCode.Unauthorized);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, prefix + "/events");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", employer);
        using var streamResponse = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        streamResponse.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await streamResponse.Content.ReadAsStreamAsync(timeout.Token));
        Check(await ReadChatEventAsync(reader, timeout.Token) == "data: refresh", "The employer can subscribe to realtime chat.");

        var payload = new { content = "  Chào anh chị, vị trí này có làm từ xa không ạ?  ", clientMessageId = Guid.NewGuid() };
        var started = await SendAsync(http, HttpMethod.Post, jobPath + "/messages", candidate, payload);
        Check(await ReadChatEventAsync(reader, timeout.Token) == "data: refresh", "A message refreshes the employer inbox through SSE.");
        var id = started.GetProperty("conversationId").GetInt64();
        var historyPath = $"{prefix}/conversations/{id}/messages";
        var retry = await SendAsync(http, HttpMethod.Post, jobPath + "/messages", candidate, payload);
        var listing = (await SendAsync(http, HttpMethod.Get, prefix + "/conversations", employer)).GetProperty("items");
        var original = (await SendAsync(http, HttpMethod.Get, historyPath, employer)).GetProperty("items").EnumerateArray().ToArray();
        Check(retry.GetProperty("message").GetProperty("id").GetInt64() == started.GetProperty("message").GetProperty("id").GetInt64()
            && listing[0].GetProperty("id").GetInt64() == id && original.Length == 1 && !original[0].GetProperty("isMine").GetBoolean()
            && original[0].GetProperty("content").GetString() == payload.content.Trim(),
            "Chat starts before applying, stores the trimmed message, and retries do not duplicate it.");
        await SendAsync(http, HttpMethod.Get, historyPath, otherCandidate, expected: HttpStatusCode.NotFound);
        await SendAsync(http, HttpMethod.Post, historyPath, otherCandidate, payload, HttpStatusCode.NotFound);
        await SendAsync(http, HttpMethod.Post, jobPath + "/messages", employer, payload, HttpStatusCode.Forbidden);

        using (var candidateRequest = new HttpRequestMessage(HttpMethod.Get, prefix + "/events"))
        {
            candidateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", candidate);
            using var candidateStream = await http.SendAsync(candidateRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            candidateStream.EnsureSuccessStatusCode();
            using var candidateReader = new StreamReader(await candidateStream.Content.ReadAsStreamAsync(timeout.Token));
            await ReadChatEventAsync(candidateReader, timeout.Token);
            await SendAsync(http, HttpMethod.Post, historyPath, employer,
                new { content = "Chào em, hiện vị trí làm hybrid.", clientMessageId = Guid.NewGuid() });
            Check(await ReadChatEventAsync(candidateReader, timeout.Token) == "data: refresh",
                "The employer reply refreshes the candidate chat through SSE.");
        }
        var updated = (await SendAsync(http, HttpMethod.Get, historyPath, candidate)).GetProperty("items").EnumerateArray().ToArray();
        var linked = await SendAsync(http, HttpMethod.Get, jobPath, candidate);
        Check(updated.Length == 2 && updated[0].GetProperty("isMine").GetBoolean() && !updated[1].GetProperty("isMine").GetBoolean()
            && linked.GetProperty("conversationId").GetInt64() == id,
            "The candidate sees the employer reply and can reopen the same conversation from the job.");

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var member = await db.Jobs.Where(item => item.Id == jobId).Select(item => item.CreatedByMember).SingleAsync();
        var previousNumber = member.ZaloNumber;
        var previousVisibility = member.ContactVisibility;
        member.ZaloNumber = "0901234567";
        member.ContactVisibility = ContactVisibilityPolicy.Serialize(new CompanyContactVisibility(true, true, false));
        await db.SaveChangesAsync();
        var privateContact = await SendAsync(http, HttpMethod.Get, jobPath, otherCandidate);
        member.ContactVisibility = ContactVisibilityPolicy.Serialize(new CompanyContactVisibility(true, true, false, true));
        await db.SaveChangesAsync();
        var publicContact = await SendAsync(http, HttpMethod.Get, jobPath, otherCandidate);
        Check(privateContact.GetProperty("zaloNumber").ValueKind == System.Text.Json.JsonValueKind.Null
            && publicContact.GetProperty("zaloNumber").GetString() == "0901234567",
            "Zalo for visitors to job details requires a separate recruiter opt-in.");
        member.ZaloNumber = previousNumber;
        member.ContactVisibility = previousVisibility;
        await db.SaveChangesAsync();
    }

    private static async Task<string?> ReadChatEventAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct);
        await reader.ReadLineAsync(ct);
        return line;
    }
}
