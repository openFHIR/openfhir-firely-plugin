using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenFhirFirelyPlugin.Auth;
using OpenFhirFirelyPlugin.Configuration;

namespace OpenFhirFirelyPlugin.Pix;

/// <summary>
/// HTTP client for an IHE PIXm patient identifier cross-reference manager: Mobile Patient Identifier
/// Cross-reference Query (ITI-83) and Patient Identity Feed FHIR (ITI-104). Always speaks FHIR R4, which PIXm
/// is defined on, whatever version the Patient has here.
/// </summary>
public class PixmClient
{
    /// <summary>Name of the HTTP client, see <see cref="PixRegistration"/>.</summary>
    public const string HttpClientName = "PixManager";

    private const string FhirJson = "application/fhir+json";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _baseUrl;
    private readonly TimeSpan _timeout;
    private readonly ClientCredentialsTokenProvider? _tokenProvider;

    public PixmClient(PixOptions options, IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
        _baseUrl = options.BaseUrl.TrimEnd('/');
        _timeout = options.Timeout;
        _tokenProvider = options.OAuth2.IsConfigured()
            ? new ClientCredentialsTokenProvider(options.OAuth2, httpClientFactory)
            : null;
    }

    /// <summary>
    /// ITI-83: the identifier that the patient known by <paramref name="source"/> has in
    /// <paramref name="targetSystem"/>. Null only when the PIX manager says so: it doesn't know the source
    /// identifier, or knows no target identifier for it.
    /// </summary>
    /// <exception cref="PixException">For every other answer, and for no answer at all.</exception>
    public async Task<string?> FindIdentifier(PatientIdentifier source, string targetSystem)
    {
        var values = await FindIdentifiers(source, targetSystem);
        if (values.Count > 1)
            throw new PixException($"PIX manager knows {values.Count} identifiers in {targetSystem} for one patient");
        return values.SingleOrDefault();
    }

    /// <summary>ITI-83: every identifier that the patient known by <paramref name="source"/> has in
    /// <paramref name="targetSystem"/>. Empty only when the PIX manager says so.</summary>
    /// <exception cref="PixException">When it gives no usable answer.</exception>
    public async Task<IReadOnlyList<string>> FindIdentifiers(PatientIdentifier source, string targetSystem) =>
        await Lookup(source, targetSystem) ?? [];

    /// <summary>ITI-83: whether the PIX manager knows <paramref name="source"/> at all.</summary>
    /// <exception cref="PixException">When it gives no usable answer.</exception>
    public async Task<bool> Knows(PatientIdentifier source, string targetSystem) =>
        await Lookup(source, targetSystem) != null;

    /// <summary>The identifiers in the target system, or null if the source identifier is unknown.</summary>
    private async Task<List<string>?> Lookup(PatientIdentifier source, string targetSystem)
    {
        var (status, body) = await Send("lookup", HttpMethod.Get,
            $"/Patient/$ihe-pix?sourceIdentifier={Token(source)}&targetSystem={Uri.EscapeDataString(targetSystem)}");

        if (status == HttpStatusCode.NotFound && IsNotFoundOutcome(body))
            return null;
        if (status != HttpStatusCode.OK)
            throw new PixException($"PIX manager lookup failed with status {(int)status}");

        try
        {
            return TargetIdentifiers(body, targetSystem);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // without the cause: a parser message can quote the body
            throw new PixException("PIX manager lookup returned something other than FHIR Parameters");
        }
    }

    /// <summary>ITI-104: creates or replaces the patient record that <paramref name="key"/> identifies.</summary>
    public async Task Feed(PatientIdentifier key, IEnumerable<PatientIdentifier> identifiers)
    {
        var patient = JsonSerializer.Serialize(new
        {
            resourceType = "Patient",
            identifier = identifiers.Select(id => new { system = id.System, value = id.Value })
        });
        var (status, _) = await Send("feed", HttpMethod.Put, $"/Patient?identifier={Token(key)}", patient);
        if ((int)status is < 200 or >= 300)
            throw new PixException($"PIX manager feed failed with status {(int)status}");
    }

    private static List<string> TargetIdentifiers(string body, string targetSystem)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.GetProperty("resourceType").GetString() != "Parameters")
            throw new JsonException();
        if (!document.RootElement.TryGetProperty("parameter", out var parameters))
            return [];

        return parameters.EnumerateArray()
            .Where(parameter => parameter.GetProperty("name").GetString() == "targetIdentifier")
            // An identifier without a system or value throws here: it must not pass for "this patient has no EHR"
            .Select(parameter => parameter.GetProperty("valueIdentifier"))
            .Where(identifier => identifier.GetProperty("system").GetString() == targetSystem)
            .Select(identifier => identifier.GetProperty("value").GetString())
            .Select(value => string.IsNullOrWhiteSpace(value) ? throw new JsonException() : value)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// PIXm answers an unknown identifier with a 404 and an OperationOutcome of code <c>not-found</c>. A bare 404
    /// comes from a wrong URL or a proxy, and must not pass for "this patient has no EHR".
    /// </summary>
    private static bool IsNotFoundOutcome(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("resourceType").GetString() == "OperationOutcome"
                && document.RootElement.GetProperty("issue").EnumerateArray()
                    .Any(issue => issue.GetProperty("code").GetString() == "not-found");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> Send(
        string action, HttpMethod method, string pathAndQuery, string? json = null)
    {
        // Covers the access token as well, and waiting for another request that is fetching it
        using var timeout = new CancellationTokenSource(_timeout);
        try
        {
            using var request = new HttpRequestMessage(method, _baseUrl + pathAndQuery);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(FhirJson));
            if (json != null)
                request.Content = new StringContent(json, Encoding.UTF8, FhirJson);
            if (_tokenProvider != null)
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer", await _tokenProvider.GetTokenAsync(timeout.Token));

            using var httpClient = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await httpClient.SendAsync(request, timeout.Token);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception ex)
        {
            throw new PixException($"PIX manager {action} failed: no answer", ex);
        }
    }

    private static string Token(PatientIdentifier identifier) =>
        Uri.EscapeDataString($"{identifier.System}|{identifier.Value}");
}
