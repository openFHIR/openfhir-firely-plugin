using OpenFhirFirelyPlugin.OpenEhr;

namespace OpenFhirFirelyPlugin.Configuration;

public enum PixMode
{
    /// <summary>On the Patient in this Firely Server only.</summary>
    Local,

    /// <summary>In a central IHE PIXm manager, with a copy on the Patient.</summary>
    Pixm
}

/// <summary>Where the EHR ID that a patient has in each CDR is kept.</summary>
public class PixOptions
{
    public PixMode Mode { get; set; } = PixMode.Local;

    /// <summary>FHIR base URL of the PIX manager. Required for <see cref="PixMode.Pixm"/>.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Identifier system under which the PIX manager knows this server's Patient ids.
    /// Required for <see cref="PixMode.Pixm"/>.
    /// </summary>
    public string PatientIdSystem { get; set; } = string.Empty;

    /// <summary>
    /// Systems of the Patient identifiers to report along with an EHR ID, such as a national patient number.
    /// </summary>
    public List<string> ReportedIdentifierSystems { get; set; } = new();

    /// <summary>Time to wait for each answer, connecting included.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Optional client_credentials token for the PIX manager.</summary>
    public ClientCredentialsConfig OAuth2 { get; set; } = new();
}
