namespace OpenFhirFirelyPlugin.OpenEhr;

public class CdrEntry
{
    private string? _ehrIdSystem;

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public AuthMethod AuthMethod { get; set; } = AuthMethod.None;
    public BasicAuthConfig BasicAuth { get; set; } = new();
    public ClientCredentialsConfig OAuth2 { get; set; } = new();

    /// <summary>
    /// The identifier system of this CDR's EHR IDs in a central PIX manager (Interceptor:Pix:Mode "pixm").
    /// Defaults to <c>&lt;baseUrl&gt;/openehr/ehr-id</c>.
    /// </summary>
    public string EhrIdSystem
    {
        get => string.IsNullOrWhiteSpace(_ehrIdSystem) ? BaseUrl.TrimEnd('/') + "/openehr/ehr-id" : _ehrIdSystem;
        set => _ehrIdSystem = value;
    }
}
