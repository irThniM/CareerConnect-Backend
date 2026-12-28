using System.Net;
using System.Net.Http.Json;
using CareerConnect.Infrastructure.Ai;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

internal static partial class DefenseDemoChecks
{
    private const string SandboxSigningSecret = "careerconnect-candidate-ai-test-key";
    private const string CandidateAiStorePath = "api/candidate/ai/store";
    private const string CandidateAiCheckoutPath = "api/candidate/ai/checkout";

    internal static async Task CheckUnstructuredCvReviewAsync()
    {
        var review = await new CandidateAiGenerator().GenerateAsync("Backend Developer", [
            new("JOB1", "job", "Yêu cầu", "Có từ 1 năm kinh nghiệm phát triển bằng C# và ASP.NET Core."),
            new("JOB2", "job", "Yêu cầu", "Nắm được REST API và Entity Framework Core."),
            new("JOB3", "job", "Yêu cầu", "Có kinh nghiệm sử dụng PostgreSQL."),
            new("JOB4", "job", "Yêu cầu", "Biết sử dụng Git."),
            new("JOB5", "job", "Khu vực", "TP. Hồ Chí Minh"),
            new("JOB6", "job", "Vị trí công việc", "Backend Developer"),
            new("CV1", "cv", "Dự án", "Dự án C# thực hành lập trình hướng đối tượng."),
            new("CV2", "cv", "Nội dung trích từ CV", "Kết nối RESTful API để hiển thị dữ liệu phim."),
            new("CV3", "cv", "Kinh nghiệm", "Thử nghiệm ASP.NET và PostgreSQLish."),
            new("CV4", "cv", "Khu vực", "TP Hồ Chí Minh"),
            new("CV5", "cv", "Vị trí công việc", "Lập trình viên")
        ], "Vietnamese", CancellationToken.None);
        Check(review.Findings.Where(finding => finding.Kind == "requirement").Select(finding => finding.Status)
                .SequenceEqual(["partial", "partial", "not_recorded", "not_recorded"])
            && review.Findings[0].EvidenceIds.SequenceEqual(["JOB1", "CV1"])
            && review.Findings[0].Recorded!.SequenceEqual(["C#"])
            && review.Findings[0].ToReview!.Any(item => item.Contains("1 năm"))
            && review.Findings[1].EvidenceIds.SequenceEqual(["JOB2", "CV2"])
            && review.Findings[1].ToReview!.Contains("Entity Framework Core")
            && review.Findings[2].EvidenceIds.SequenceEqual(["JOB3"]),
            "Prose requirements cite CV skills without treating partial evidence as a full match.");
        Check(review.Findings.Where(finding => finding.Kind == "context").Select(finding => finding.Status)
                .SequenceEqual(["matched", "partial"])
            && review.Findings.Single(finding => finding.Requirement == "Khu vực").EvidenceIds.SequenceEqual(["JOB5", "CV4"]),
            "Matching region and related job titles are reported separately from CV requirements.");
        await CheckMatchingPolicyAsync();
    }

    private static async Task CheckCandidateAiAsync(HttpClient http, DemoCvReview model, DemoVnpayQuery paymentQuery, long jobId,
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
        Check(report.GetProperty("credits").GetInt32() == 0 && findings.GetArrayLength() >= 3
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
        Check(checkoutUrl.Host == "sandbox.vnpaytest.vn" && checkoutUrl.Query.Contains("vnp_Amount=7000000")
            && checkoutUrl.Query.Contains("ai-credits") && (await SendAsync(http, HttpMethod.Post, CandidateAiCheckoutPath, candidateToken, cart))
                .GetProperty("reference").GetString() == reference,
            "The cart creates one reusable Sandbox checkout with a server-calculated amount.");
        await SendAsync(http, HttpMethod.Get, $"api/candidate/ai/orders/{reference}", otherToken, expected: HttpStatusCode.NotFound);

        var callback = "api/company/billing/vnpay/ipn";
        var unsigned = await SendAsync(http, HttpMethod.Get, $"{callback}?vnp_TxnRef={reference}&vnp_Amount=7000000");
        var wrongAmount = await SendAsync(http, HttpMethod.Get, $"{callback}?{VnpayCallback(reference, 1)}");
        Check(unsigned.GetProperty("RspCode").GetString() == "97" && wrongAmount.GetProperty("RspCode").GetString() == "04"
            && await StoreCredits(http, candidateToken) == 0, "Invalid callback data leaves the candidate's balance unchanged.");
        var confirmReturn = $"api/candidate/ai/orders/{reference}/confirm-return";
        var returnFields = SignedReturn(reference, 7000000);
        await SendAsync(http, HttpMethod.Post, confirmReturn, otherToken, returnFields, HttpStatusCode.NotFound);
        await SendAsync(http, HttpMethod.Post, confirmReturn, candidateToken, SignedReturn(reference, 1), HttpStatusCode.BadRequest);
        await SendAsync(http, HttpMethod.Post, confirmReturn, candidateToken, SignedReturn(reference, 7000000, "24"), HttpStatusCode.BadRequest);
        var unsignedReturn = new Dictionary<string, string>(returnFields);
        unsignedReturn.Remove("vnp_SecureHash");
        await SendAsync(http, HttpMethod.Post, confirmReturn, candidateToken, unsignedReturn, HttpStatusCode.BadRequest);
        var confirmed = await SendAsync(http, HttpMethod.Post, confirmReturn, candidateToken, returnFields);
        var repeated = await SendAsync(http, HttpMethod.Get, $"{callback}?{VnpayCallback(reference, 7000000)}");
        var paid = await SendAsync(http, HttpMethod.Get, $"api/candidate/ai/orders/{reference}", candidateToken);
        Check(confirmed.GetProperty("status").GetString() == "SUCCESS" && repeated.GetProperty("RspCode").GetString() == "02"
            && paid.GetProperty("status").GetString() == "SUCCESS" && await StoreCredits(http, candidateToken) == 16
            && await StoreCredits(http, otherToken) == 1, "A signed browser return credits the candidate once even when the IPN arrives later.");

        var newReview = await SendAsync(http, HttpMethod.Post, analysis, candidateToken, english);
        Check(!newReview.GetProperty("reused").GetBoolean() && newReview.GetProperty("credits").GetInt32() == 15,
            "Purchased credits are available for a new CV analysis.");

        var lostIpn = await SendAsync(http, HttpMethod.Post, CandidateAiCheckoutPath, candidateToken,
            new { checkoutId = Guid.NewGuid(), lines = new[] { new { packageId = "three", quantity = 1 } }, expectedAmount = 15000 });
        var lostReference = lostIpn.GetProperty("reference").GetString()!;
        var queryPath = $"api/candidate/ai/orders/{lostReference}/reconcile";
        await SendAsync(http, HttpMethod.Post, queryPath, otherToken, expected: HttpStatusCode.NotFound);
        Check(paymentQuery.Calls == 0, "A different candidate cannot look up the merchant transaction.");

        paymentQuery.Amount = 1;
        await SendAsync(http, HttpMethod.Post, queryPath, candidateToken, expected: HttpStatusCode.ServiceUnavailable);
        paymentQuery.Amount = 1500000;
        paymentQuery.InvalidSignature = true;
        await SendAsync(http, HttpMethod.Post, queryPath, candidateToken, expected: HttpStatusCode.ServiceUnavailable);
        paymentQuery.InvalidSignature = false;
        paymentQuery.ProviderError = true;
        await SendAsync(http, HttpMethod.Post, queryPath, candidateToken, expected: HttpStatusCode.ServiceUnavailable);
        var unverifiedPayment = await SendAsync(http, HttpMethod.Get, $"api/candidate/ai/orders/{lostReference}", candidateToken);
        Check(unverifiedPayment.GetProperty("status").GetString() == "PENDING" && await StoreCredits(http, candidateToken) == 15,
            "A wrong amount, an invalid signature or a temporary QueryDR error leaves the order pending.");

        paymentQuery.ProviderError = false;
        var reconciled = await SendAsync(http, HttpMethod.Post, queryPath, candidateToken);
        var duplicateQuery = await SendAsync(http, HttpMethod.Post, queryPath, candidateToken);
        var lateIpn = await SendAsync(http, HttpMethod.Get, $"{callback}?{VnpayCallback(lostReference, 1500000)}");
        Check(reconciled.GetProperty("status").GetString() == "SUCCESS" && paymentQuery.Calls == 4
            && duplicateQuery.GetProperty("status").GetString() == "SUCCESS"
            && lateIpn.GetProperty("RspCode").GetString() == "02" && await StoreCredits(http, candidateToken) == 18,
            "A confirmed QueryDR settles a missing IPN, caches the outcome, and credits the wallet once.");
    }

    private static async Task<int> StoreCredits(HttpClient http, string token) =>
        (await SendAsync(http, HttpMethod.Get, CandidateAiStorePath, token)).GetProperty("credits").GetInt32();

    private static Dictionary<string, string> SignedReturn(string reference, long amount, string code = "00") =>
        QueryHelpers.ParseQuery(VnpayCallback(reference, amount, code)).ToDictionary(pair => pair.Key, pair => pair.Value.ToString());

    private static string VnpayCallback(string reference, long amount, string code = "00")
    {
        var data = $"vnp_Amount={amount}&vnp_ResponseCode={code}&vnp_TmnCode=FIXTURE&vnp_TransactionStatus={code}&vnp_TxnRef={reference}";
        var hash = HMACSHA512.HashData(Encoding.UTF8.GetBytes(SandboxSigningSecret), Encoding.UTF8.GetBytes(data));
        return $"{data}&vnp_SecureHash={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private sealed class DemoVnpayQuery : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public long Amount { get; set; }
        public bool InvalidSignature { get; set; }
        public bool ProviderError { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Calls++;
            var query = (await message.Content!.ReadFromJsonAsync<Dictionary<string, string>>(cancellationToken: ct))!;
            var requestData = string.Join("|", new[]
            {
                query["vnp_RequestId"], "2.1.0", "querydr", "FIXTURE", query["vnp_TxnRef"],
                query["vnp_TransactionDate"], query["vnp_CreateDate"], "127.0.0.1", query["vnp_OrderInfo"]
            });
            Check(message.RequestUri?.AbsoluteUri == "https://sandbox.vnpaytest.vn/merchant_webapi/api/transaction"
                && query["vnp_Command"] == "querydr" && query["vnp_IpAddr"] == "127.0.0.1"
                && query["vnp_SecureHash"] == Hash(requestData), "QueryDR uses the Sandbox endpoint and signs the prescribed fields.");

            if (ProviderError)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { vnp_ResponseCode = "99" }) };

            var paymentDate = query["vnp_TransactionDate"];
            var reference = query["vnp_TxnRef"];
            var response = new Dictionary<string, object>
            {
                ["vnp_ResponseId"] = "fixture01", ["vnp_Command"] = "querydr", ["vnp_ResponseCode"] = "00",
                ["vnp_Message"] = "Success", ["vnp_TmnCode"] = "FIXTURE", ["vnp_TxnRef"] = reference,
                ["vnp_Amount"] = Amount, ["vnp_BankCode"] = "NCB", ["vnp_PayDate"] = paymentDate,
                ["vnp_TransactionNo"] = "987654321", ["vnp_TransactionType"] = "01",
                ["vnp_TransactionStatus"] = "00", ["vnp_OrderInfo"] = "Demo order"
            };
            var hash = Hash(FormattableString.Invariant(
                $"fixture01|querydr|00|Success|FIXTURE|{reference}|{Amount}|NCB|{paymentDate}|987654321|01|00|Demo order||"));
            response["vnp_SecureHash"] = InvalidSignature ? new string('0', 128) : hash;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }

        private static string Hash(string input) => Convert.ToHexString(HMACSHA512.HashData(
            Encoding.UTF8.GetBytes(SandboxSigningSecret), Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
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
