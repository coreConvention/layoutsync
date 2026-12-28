using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LayoutSync.Configuration;

namespace LayoutSync.Services;

/// <summary>
/// The API a run asks about its write-policy files. <see cref="Endpoint"/> is null when no address
/// is known, and then nothing is checked.
/// </summary>
/// <param name="Endpoint">The full address of the check call, or null.</param>
/// <param name="BaseUrl">The API address as shown to the operator, or null.</param>
public sealed record WritePolicyCheckTarget(Uri? Endpoint, string? BaseUrl)
{
    /// <summary>The check call. It stores nothing.</summary>
    internal const string CheckPath = "/api/write-policy-check";

    /// <summary>Where a locally running API listens.</summary>
    private const string LocalApiUrl = "http://localhost:7071";

    /// <summary>
    /// The API for this run: <paramref name="apiUrl"/> when given, else the default local API when
    /// the run syncs the default local database, else none. An API is not guessed for any other
    /// database, the same name on another machine or port included, because the API that serves it
    /// is what decides which policy files are valid there, and another one (an older version, say)
    /// could refuse a file that is fine.
    /// </summary>
    public static WritePolicyCheckTarget Resolve(string? apiUrl, RavenDbOptions raven)
    {
        string? baseUrl = !string.IsNullOrWhiteSpace(apiUrl)
            ? apiUrl.Trim().TrimEnd('/')
            : IsDefaultLocalDatabase(raven) ? LocalApiUrl : null;

        return baseUrl is null ? new(null, null) : new(new Uri(baseUrl + CheckPath), baseUrl);
    }

    private static bool IsDefaultLocalDatabase(RavenDbOptions raven)
    {
        RavenDbOptions defaults = new();
        return Uri.TryCreate(raven.Url, UriKind.Absolute, out Uri? url)
            && url.IsLoopback
            && url.Port == new Uri(defaults.Url).Port
            && string.Equals(raven.Database, defaults.Database, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The API address to use: <c>--api-url</c> when given, else the configured one, but only while
    /// the run targets the configured database. A command line that names another database would
    /// otherwise send that database's policies to the wrong API and report its verdict as the check.
    /// </summary>
    /// <param name="cliApiUrl">The <c>--api-url</c> value.</param>
    /// <param name="configuredApiUrl">The <c>SyncOptions:ApiUrl</c> setting.</param>
    /// <param name="configured">The database in the settings, before the command line.</param>
    /// <param name="target">The database this run syncs.</param>
    public static string? ChooseApiUrl(
        string? cliApiUrl, string? configuredApiUrl, RavenDbOptions configured, RavenDbOptions target)
    {
        if (!string.IsNullOrEmpty(cliApiUrl))
            return cliApiUrl;

        // Uri equality ignores case in the host only: a proxy can serve different servers by path.
        bool sameDatabase =
            Uri.TryCreate(configured.Url.TrimEnd('/'), UriKind.Absolute, out Uri? configuredUrl)
            && Uri.TryCreate(target.Url.TrimEnd('/'), UriKind.Absolute, out Uri? targetUrl)
            && configuredUrl == targetUrl
            && string.Equals(configured.Database, target.Database, StringComparison.OrdinalIgnoreCase);
        return sameDatabase ? configuredApiUrl : null;
    }

    /// <summary>
    /// Null when <paramref name="apiUrl"/> is absent or a usable API address, else the error to
    /// print. Only scheme, host and port are accepted: a path would silently point the check at an
    /// address that does not answer it, and a password would end up in logs.
    /// </summary>
    public static string? ValidateUrl(string? apiUrl)
    {
        if (string.IsNullOrWhiteSpace(apiUrl))
            return null;

        bool usable = Uri.TryCreate(apiUrl.Trim(), UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.PathAndQuery == "/"
            && uri.Fragment.Length == 0
            && uri.UserInfo.Length == 0;

        return usable
            ? null
            : "--api-url (or SyncOptions:ApiUrl) must be the API's http or https address with no path, query or user name, for example https://api.example.com or http://localhost:7071.";
    }
}

/// <summary>What the API said about one write-policy file.</summary>
public enum WritePolicyCheckOutcome
{
    /// <summary>The API would store it.</summary>
    Accepted,

    /// <summary>The API would refuse it; the detail holds its messages.</summary>
    Refused,

    /// <summary>The API gave no verdict; the detail says why. Never treat this as accepted in a log.</summary>
    NotChecked,
}

/// <summary>One verdict: the outcome, and the API's messages or the reason there is no verdict.</summary>
public sealed record WritePolicyCheckResult(WritePolicyCheckOutcome Outcome, string Detail);

/// <summary>
/// Asks the API whether it would accept a write policy. The sync writes straight to the database,
/// so without this a policy the API refuses would be stored with no error and then grant nothing.
/// The rules stay in the API: this class sends the document and reads the answer.
/// </summary>
/// <remarks>
/// Anything other than the API's own "valid" or "refused" answer is <see cref="WritePolicyCheckOutcome.NotChecked"/>,
/// so an old API, a sign-in page or a proxy error can never pass for a check. Once the API turns out
/// to be unavailable, the rest of the run is not checked either: asking again for every file would
/// only add waiting. An API that is only busy is still asked about every file, but it is waited for
/// once. <see cref="Reset"/> starts over.
/// </remarks>
/// <param name="http">The client: <see cref="CreateClient"/>, except in tests.</param>
/// <param name="target">The API to ask.</param>
/// <param name="wait">Waits between attempts; tests replace it.</param>
public sealed class WritePolicyChecker(
    HttpClient http,
    WritePolicyCheckTarget target,
    Func<TimeSpan, CancellationToken, Task>? wait = null)
{
    /// <summary>Tries per file when the API is busy, restarting or drops the connection.</summary>
    private const int MaxAttempts = 3;

    /// <summary>Longest wait an API can ask for. One request-limit window is a minute.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(70);

    private const int MaxDetailLength = 2000;

    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;
    private string? _unavailable;
    private bool _busy;

    /// <summary>
    /// The client the check is made with. No redirects: a sign-in page must not pass for the API.
    /// No cookies: a gateway's session cookie sent back would be a credential, and this call carries
    /// none. The timeout covers a hosted API that has to start first.
    /// </summary>
    public static HttpClient CreateClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>The API this checker asks.</summary>
    public WritePolicyCheckTarget Target { get; } = target;

    /// <summary>Forgets that the API was unavailable or busy. Called before each batch and each watched file.</summary>
    public void Reset()
    {
        _unavailable = null;
        _busy = false;
    }

    /// <summary>
    /// Asks about <paramref name="policy"/>, which must be the document exactly as it would be stored.
    /// </summary>
    public async Task<WritePolicyCheckResult> CheckAsync(JsonObject policy, CancellationToken ct)
    {
        if (Target.Endpoint is null)
            return NotChecked("no API address is known for this database, so pass --api-url with the address of the API that serves it");
        if (_unavailable is not null)
            return NotChecked(_unavailable);

        string json = policy.ToJsonString();
        for (int attempt = 1; ; attempt++)
        {
            TimeSpan retryAfter = TimeSpan.FromSeconds(2 * attempt);
            string problem;
            bool busy = false;
            try
            {
                using StringContent body = new(json, Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await http.PostAsync(Target.Endpoint, body, ct);
                if (!IsTransient(response.StatusCode))
                {
                    // Not ReadAsStringAsync: it throws on a charset it does not know, and JSON is UTF-8.
                    string answer = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(ct)).TrimStart('\uFEFF');
                    try
                    {
                        return Read(response.StatusCode, answer);
                    }
                    catch (InvalidOperationException)
                    {
                        // Half a surrogate pair parses, and throws when the text is read. Only the status is usable.
                        return Read(response.StatusCode, "");
                    }
                }

                // A gateway that timed out took its time doing so, so it counts as unavailable instead.
                busy = response.StatusCode != HttpStatusCode.GatewayTimeout;
                problem = $"the API at {Target.BaseUrl} kept answering {(int)response.StatusCode}";
                retryAfter = RequestedWait(response.Headers.RetryAfter) ?? retryAfter;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Unavailable($"the API at {Target.BaseUrl} did not answer in time");
            }
            catch (HttpRequestException ex)
            {
                problem = $"the API at {Target.BaseUrl} could not be reached ({OneLine(ex.Message)})";
                // No connection at all is the ordinary case of a sync with no API running, and an
                // address that never answers already took its time. Only a dropped one is tried again.
                if (ex.HttpRequestError is HttpRequestError.ConnectionError
                    or HttpRequestError.NameResolutionError
                    or HttpRequestError.SecureConnectionError)
                {
                    return Unavailable(problem);
                }
            }

            // One spell of waiting per run: once the API was busy, no later file is tried twice.
            if (_busy || attempt == MaxAttempts)
            {
                if (!busy)
                    return Unavailable(problem);
                _busy = true;
                return NotChecked(problem);
            }

            await _wait(retryAfter, ct);
        }
    }

    private WritePolicyCheckResult Read(HttpStatusCode status, string body)
    {
        JsonObject? answer = ParseObject(body);
        JsonObject? errors = answer?["errors"] as JsonObject;
        string? title = Text(answer?["title"]);
        string? detail = Text(answer?["detail"]);
        // The API's problem JSON repeats the status. A gateway's own error body usually does not.
        bool repeatsStatus = answer?["status"] is JsonValue code
            && code.TryGetValue(out int number) && number == (int)status;

        switch (status)
        {
            case HttpStatusCode.OK:
                return answer?["errors"] is null
                       && answer?["valid"] is JsonValue valid && valid.TryGetValue(out bool isValid) && isValid
                    ? new WritePolicyCheckResult(WritePolicyCheckOutcome.Accepted, "")
                    : Unavailable($"what {Target.BaseUrl} returned is not a write-policy check answer; check the address");

            // The validator refused the policy: one message list per field.
            case HttpStatusCode.UnprocessableEntity when errors is not null:
                return Refused(errors.Count == 0
                    ? "no reason given"
                    : string.Join("; ", errors.Select(error => $"{error.Key}: {Messages(error.Value)}")));

            // The API could not read the document as a policy at all, so there is no field to name.
            case HttpStatusCode.BadRequest when repeatsStatus && (title ?? detail) is not null:
                return Refused(string.Join(": ", new[] { title, detail }.OfType<string>()));

            // About this one document, so the next file may still get a verdict.
            case HttpStatusCode.BadRequest:
            case HttpStatusCode.UnprocessableEntity:
            case HttpStatusCode.RequestEntityTooLarge:
            case HttpStatusCode.InternalServerError:
                return NotChecked($"the API at {Target.BaseUrl} answered {(int)status} with no verdict");

            case HttpStatusCode.NotFound:
                return Unavailable($"the API at {Target.BaseUrl} does not have the check (404); it is an older version, or the address is wrong");

            default:
                return Unavailable($"the API at {Target.BaseUrl} answered {(int)status} with no verdict");
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status
        is HttpStatusCode.TooManyRequests
        or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable
        or HttpStatusCode.GatewayTimeout;

    private static TimeSpan? RequestedWait(RetryConditionHeaderValue? header)
    {
        TimeSpan? asked = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
        return asked is { } wait ? TimeSpan.FromTicks(Math.Clamp(wait.Ticks, 0, MaxWait.Ticks)) : null;
    }

    private static JsonObject? ParseObject(string body)
    {
        try
        {
            // A key given twice would otherwise parse here and throw when the object is read.
            return JsonNode.Parse(body, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Messages(JsonNode? value) => value is JsonArray list
        ? string.Join(" ", list.Select(item => Text(item) ?? item?.ToJsonString()))
        : Text(value) ?? value?.ToJsonString() ?? "";

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static WritePolicyCheckResult Refused(string detail) => new(WritePolicyCheckOutcome.Refused, OneLine(detail));

    private static WritePolicyCheckResult NotChecked(string reason) => new(WritePolicyCheckOutcome.NotChecked, reason);

    private WritePolicyCheckResult Unavailable(string reason)
    {
        _unavailable = reason;
        return NotChecked(reason);
    }

    /// <summary>
    /// Messages quote key names from the checked file. A line break in one could forge a log line,
    /// and CI runners execute some log lines, so control characters become spaces.
    /// </summary>
    private static string OneLine(string text)
    {
        string line = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));
        return line.Length <= MaxDetailLength ? line : line[..MaxDetailLength] + "...";
    }
}
