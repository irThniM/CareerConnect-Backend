using System.Net;
using CareerConnect.Infrastructure.Ai;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static partial class DefenseDemoChecks
{
    private const string SandboxSigningSecret = "careerconnect-candidate-ai-test-key";
    private const string CandidateAiStorePath = "api/candidate/ai/store";
    private const string CandidateAiCheckoutPath = "api/candidate/ai/checkout";

    private static async Task CheckCandidateAiAsync(HttpClient http, DemoCvReview model, long jobId,
        string candidateToken, string otherToken, string employerToken)
    {
        var analysis = $"api/candidate/ai/jobs/{jobId}/analysis";
        var vietnamese = new { consent = true, language = "vi" };
        var english = new { consent = true, language = "en" };
        await SendAsync(http, HttpMethod.Get, CandidateAiStorePath, employerToken, expected: HttpStatusCode.Forbidden);
        await SendAsync(http, HttpMethod.Post, analysis, candidateToken, new { consent = false, language = "vi" },
            HttpStatusCode.BadRequest);
        Check(await StoreCredits(http, candidateToken) == 1, "The candidate starts with one free AI credit.");

        model.FailNext = true;
        await SendAsync(http, HttpMethod.Post, analysis, candidateToken, vietnamese, HttpStatusCode.ServiceUnavailable);
        Check(await StoreCredits(http, candidateToken) == 1, "A failed local review uses no credit.");

        var pause = model.PauseNext();
        var running = SendAsync(http, HttpMethod.Post, analysis, candidateToken, vietnamese);
        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            await SendAsync(http, HttpMethod.Post, analysis, candidateToken, english, HttpStatusCode.Conflict);
        }
        finally
        {
            pause.Release.TrySetResult();
        }
        var report = await running;
        var findings = report.GetProperty("review").GetProperty("findings");
        var citations = report.GetProperty("review").GetProperty("sources").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, item => item.GetProperty("source").GetString());
        Check(report.GetProperty("credits").GetInt32() == 0 && findings.GetArrayLength() == 3
            && findings.EnumerateArray().Any(item => item.GetProperty("requirement").GetString() == "Docker"
                && item.GetProperty("status").GetString() == "not_recorded")
            && findings.EnumerateArray().Where(item => item.GetProperty("status").GetString() == "matched").All(item =>
                item.GetProperty("evidenceIds").EnumerateArray().Any(id => citations[id.GetString()!] == "cv")),
            "The local review cites recorded skills and debits exactly one credit.");
        var cached = await SendAsync(http, HttpMethod.Post, analysis, candidateToken, vietnamese);
        Check(cached.GetProperty("reused").GetBoolean() && model.Calls == 2,
            "The same analysis is reusable at zero balance without running the local review again.");
        await SendAsync(http, HttpMethod.Post, analysis, candidateToken, english, (HttpStatusCode)402);

        var checkoutId = Guid.NewGuid();
        var lines = new[] { new { packageId = "three", quantity = 2 }, new { packageId = "ten", quantity = 1 } };
        await SendAsync(http, HttpMethod.Post, CandidateAiCheckoutPath, candidateToken,
            new { checkoutId, lines, expectedAmount = 100 }, HttpStatusCode.BadRequest);
        var cart = new { checkoutId, lines, expectedAmount = 70000 };
        var checkout = await SendAsync(http, HttpMethod.Post, CandidateAiCheckoutPath, candidateToken, cart);
        var reference = checkout.GetProperty("reference").GetString()!;
        var checkoutUrl = new Uri(checkout.GetProperty("checkoutUrl").GetString()!);
        Check(checkoutUrl.Host == "sandbox.vnpayment.vn" && checkoutUrl.Query.Contains("vnp_Amount=7000000")
            && checkoutUrl.Query.Contains("ai-credits") && (await SendAsync(http, HttpMethod.Post, CandidateAiCheckoutPath, candidateToken, cart))
                .GetProperty("reference").GetString() == reference,
            "The cart creates one reusable Sandbox checkout with a server-calculated amount.");
        await SendAsync(http, HttpMethod.Get, $"api/candidate/ai/orders/{reference}", otherToken, expected: HttpStatusCode.NotFound);

        var callback = "api/company/billing/vnpay/ipn";
        var unsigned = await SendAsync(http, HttpMethod.Get, $"{callback}?vnp_TxnRef={reference}&vnp_Amount=7000000");
        var wrongAmount = await SendAsync(http, HttpMethod.Get, $"{callback}?{VnpayCallback(reference, 1)}");
        Check(unsigned.GetProperty("RspCode").GetString() == "97" && wrongAmount.GetProperty("RspCode").GetString() == "04"
            && await StoreCredits(http, candidateToken) == 0, "Invalid callback data leaves the candidate's balance unchanged.");
        var confirmed = await SendAsync(http, HttpMethod.Get, $"{callback}?{VnpayCallback(reference, 7000000)}");
        var repeated = await SendAsync(http, HttpMethod.Get, $"{callback}?{VnpayCallback(reference, 7000000)}");
        var paid = await SendAsync(http, HttpMethod.Get, $"api/candidate/ai/orders/{reference}", candidateToken);
        Check(confirmed.GetProperty("RspCode").GetString() == "00" && repeated.GetProperty("RspCode").GetString() == "02"
            && paid.GetProperty("status").GetString() == "SUCCESS" && await StoreCredits(http, candidateToken) == 16
            && await StoreCredits(http, otherToken) == 1, "A signed Sandbox IPN grants the purchased 16 credits once to the order owner.");

        var newReview = await SendAsync(http, HttpMethod.Post, analysis, candidateToken, english);
        Check(!newReview.GetProperty("reused").GetBoolean() && newReview.GetProperty("credits").GetInt32() == 15,
            "Purchased credits are available for a new CV analysis.");
    }

    private static async Task<int> StoreCredits(HttpClient http, string token) =>
        (await SendAsync(http, HttpMethod.Get, CandidateAiStorePath, token)).GetProperty("credits").GetInt32();

    private static string VnpayCallback(string reference, long amount)
    {
        var data = $"vnp_Amount={amount}&vnp_ResponseCode=00&vnp_TmnCode=FIXTURE&vnp_TransactionStatus=00&vnp_TxnRef={reference}";
        var hash = HMACSHA512.HashData(Encoding.UTF8.GetBytes(SandboxSigningSecret), Encoding.UTF8.GetBytes(data));
        return $"{data}&vnp_SecureHash={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private sealed class DemoCvReview : ICandidateAiGenerator
    {
        private (TaskCompletionSource Entered, TaskCompletionSource Release)? _pause;
        private int _calls;
        public int Calls => _calls;
        public bool FailNext { get; set; }

        public (TaskCompletionSource Entered, TaskCompletionSource Release) PauseNext()
        {
            var pause = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _pause = pause;
            return pause;
        }

        private readonly CandidateAiGenerator _review = new();
        public string Model => _review.Model;

        public async Task<AiReview> GenerateAsync(string title, AiEvidence[] sources, string language, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Check(sources.All(source => !source.Text.Contains("@example.test")), "The local review receives redacted evidence.");
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidDataException("Controlled analysis failure.");
            }
            if (_pause is { } pause)
            {
                _pause = null;
                pause.Entered.TrySetResult();
                await pause.Release.Task.WaitAsync(ct);
            }
            return await _review.GenerateAsync(title, sources, language, ct);
        }
    }
}
