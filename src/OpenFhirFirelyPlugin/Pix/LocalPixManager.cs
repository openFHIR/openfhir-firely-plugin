using Microsoft.Extensions.Logging;
using OpenFhirFirelyPlugin.OpenEhr;

namespace OpenFhirFirelyPlugin.Pix;

/// <summary>
/// Keeps EHR IDs on the Patient in this Firely Server and nowhere else: one identifier per CDR, with the CDR's
/// id as assigner display.
/// </summary>
public class LocalPixManager : IPixManager
{
    private readonly IPatientStore _patients;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LocalPixManager> _logger;

    public LocalPixManager(
        IPatientStore patients,
        IHttpClientFactory httpClientFactory,
        ILogger<LocalPixManager> logger)
    {
        _patients = patients;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<string?> ResolveEhrId(string patientId, CdrEntry cdr)
    {
        var identifiers = await _patients.ReadIdentifiers(patientId);
        if (identifiers == null)
            _logger.LogWarning("PIX lookup: patient {PatientId} not found", patientId);
        return identifiers == null ? null : EhrIdOf(identifiers, cdr);
    }

    public async Task<string> EnsureEhr(string patientId, CdrEntry cdr) =>
        await ResolveEhrId(patientId, cdr) ?? (await ProvisionEhrs(patientId, [cdr]))[0].EhrId;

    public async Task<IReadOnlyList<EhrLink>> ProvisionEhrs(string patientId, IReadOnlyList<CdrEntry> cdrs)
    {
        var links = new List<EhrLink>();
        foreach (var cdr in cdrs)
            links.Add(await Link(patientId, cdr, await CreateEhr(cdr)));
        return links;
    }

    internal Task<string> CreateEhr(CdrEntry cdr) => new OpenEhrCdrClient(cdr, _httpClientFactory).CreateEhr();

    /// <summary>Saves the EHR ID on the patient, replacing one already there for the same CDR.</summary>
    internal async Task<EhrLink> Link(string patientId, CdrEntry cdr, string ehrId)
    {
        var link = new EhrLink(cdr.Id, ehrId);
        await _patients.SaveEhrId(patientId, link);
        _logger.LogInformation("Patient {PatientId} linked to an EHR in CDR '{CdrId}'", patientId, cdr.Id);
        return link;
    }

    internal static string? EhrIdOf(IEnumerable<PatientIdentifier> identifiers, CdrEntry cdr) =>
        identifiers.FirstOrDefault(id => id.IsEhrIdIn(cdr.Id))?.Value;
}
