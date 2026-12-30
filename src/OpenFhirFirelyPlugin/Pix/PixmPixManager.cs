using Microsoft.Extensions.Logging;
using OpenFhirFirelyPlugin.Configuration;
using OpenFhirFirelyPlugin.OpenEhr;

namespace OpenFhirFirelyPlugin.Pix;

/// <summary>
/// Looks EHR IDs up in a central PIX manager and reports every EHR it creates there, so that others (such as an
/// openEHR federation gateway) can find them too.
/// </summary>
/// <remarks>
/// The Patient in Firely still gets a copy of each EHR ID, as with <see cref="LocalPixManager"/>, for clients that
/// read it there. The PIX manager's answer always wins over the copy.
/// </remarks>
public class PixmPixManager : IPixManager
{
    private readonly PixmClient _client;
    private readonly LocalPixManager _local;
    private readonly IPatientStore _patients;
    private readonly OpenEhrCdrRegistry _cdrRegistry;
    private readonly PixOptions _options;
    private readonly ILogger<PixmPixManager> _logger;

    public PixmPixManager(
        PixmClient client,
        LocalPixManager local,
        IPatientStore patients,
        OpenEhrCdrRegistry cdrRegistry,
        PixOptions options,
        ILogger<PixmPixManager> logger)
    {
        _client = client;
        _local = local;
        _patients = patients;
        _cdrRegistry = cdrRegistry;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Asks by this server's patient id first, then by the identifiers that are reported. The second step finds the
    /// EHR of a person who is registered here more than once, or in another server.
    /// </summary>
    public async Task<string?> ResolveEhrId(string patientId, CdrEntry cdr)
    {
        var ehrId = await FindByPatientId(patientId, cdr);
        if (ehrId != null)
            return ehrId;

        var identifiers = await _patients.ReadIdentifiers(patientId);
        return identifiers == null ? null : await FindByReportedIdentifiers(patientId, identifiers, cdr);
    }

    /// <summary>
    /// An EHR that is only found by a reported identifier is linked to this patient too. Patients created with PUT or
    /// in a bundle have no link yet, and without one a later correction of that identifier would lose the EHR.
    /// </summary>
    /// <remarks>
    /// The EHRs that the patient has already are reported again first. If an earlier update could not be reported, they
    /// still have the old identifiers, and a new EHR with the current ones would contradict them.
    /// </remarks>
    public async Task<string> EnsureEhr(string patientId, CdrEntry cdr)
    {
        var ehrId = await FindByPatientId(patientId, cdr);
        if (ehrId != null)
            return ehrId;

        var identifiers = await _patients.ReadIdentifiers(patientId);
        if (identifiers != null)
            await OnPatientUpdated(patientId, identifiers);
        return (await Provision(patientId, [cdr], isNew: false))[0].EhrId;
    }

    /// <summary>
    /// Creates an EHR only when the PIX manager knows none. The EHR IDs that a new patient was sent with are removed, for
    /// every CDR: they can belong to the patient that this one was copied from.
    /// </summary>
    public Task<IReadOnlyList<EhrLink>> ProvisionEhrs(string patientId, IReadOnlyList<CdrEntry> cdrs) =>
        Provision(patientId, cdrs, isNew: true);

    /// <summary>
    /// Links the EHR that the PIX manager knows. If there is none, an existing patient's own copy comes next: it was
    /// never reported, because the patient predates the PIX manager or a report failed. Else creates an EHR.
    /// </summary>
    /// <remarks>
    /// Asking first also means that nothing is created while the PIX manager is down. And nothing is reported until
    /// every EHR exists: if one CDR fails while a patient is being created, the patient is deleted again, and the PIX
    /// manager must not be left with links to it.
    /// </remarks>
    private async Task<IReadOnlyList<EhrLink>> Provision(
        string patientId, IReadOnlyList<CdrEntry> cdrs, bool isNew)
    {
        var identifiers = await _patients.ReadIdentifiers(patientId)
            ?? throw new InvalidOperationException($"Patient {patientId} not found for EHR provisioning");

        var known = new List<string?>();
        foreach (var cdr in cdrs)
            known.Add(await FindEhrId(patientId, identifiers, cdr)
                ?? (isNew ? null : await FindUnreported(patientId, identifiers, cdr)));

        if (isNew && identifiers.Any(identifier => identifier.IsEhrId))
            await _patients.RemoveEhrIds(patientId);

        var links = new List<EhrLink>();
        foreach (var (cdr, ehrId) in cdrs.Zip(known))
            links.Add(await _local.Link(patientId, cdr, ehrId ?? await _local.CreateEhr(cdr)));

        foreach (var (cdr, link) in cdrs.Zip(links))
            await Report(patientId, identifiers, cdr, link.EhrId);
        return links;
    }

    /// <summary>
    /// Reports the patient's EHRs again. The update is already saved, so when this fails the client has to repeat it.
    /// That is why it doesn't matter whether an identifier changed: the repeated update changes nothing.
    /// </summary>
    /// <remarks>
    /// All EHRs are looked up before the first one is reported. Between two reports, the PIX manager has the old
    /// identifiers in one record and the new ones in another, and may refuse to say whose they are. If a report fails,
    /// the old identifiers are reported again, or the repeated update would run into that refusal.
    /// </remarks>
    public async Task OnPatientUpdated(string patientId, IReadOnlyList<PatientIdentifier> identifiers)
    {
        var ehrs = new List<(CdrEntry Cdr, string EhrId)>();
        foreach (var cdr in _cdrRegistry.Entries())
        {
            var ehrId = await FindEhrId(patientId, identifiers, cdr);
            if (ehrId != null)
                ehrs.Add((cdr, ehrId));
        }

        // A single record can't contradict another one of this patient, so there is nothing to restore
        var before = new List<IReadOnlyList<PatientIdentifier>>();
        if (ehrs.Count > 1)
            foreach (var (cdr, ehrId) in ehrs)
                before.Add(await FindReported(cdr, ehrId));

        var attempted = 0;
        try
        {
            foreach (var (cdr, ehrId) in ehrs)
            {
                attempted++;
                await Report(patientId, identifiers, cdr, ehrId);
            }
        }
        catch (PixException)
        {
            // Also for the EHR whose report failed: it may have been stored, and only the answer got lost
            foreach (var ((cdr, ehrId), old) in ehrs.Take(attempted).Zip(before))
                await Restore(patientId, cdr, ehrId, old);
            throw;
        }
    }

    /// <summary>
    /// What the PIX manager has for an EHR now: Patient ids and reported identifiers. Firely can't tell: it only has
    /// the updated Patient, the version before it may never have been reported, and the EHR may have been reported for
    /// another Patient of the same person.
    /// </summary>
    /// <remarks>
    /// PIXm answers for a person, not for one record. That is the same unless the person has other records, and then
    /// these are identifiers that the PIX manager already takes for the same person's.
    /// </remarks>
    private async Task<IReadOnlyList<PatientIdentifier>> FindReported(CdrEntry cdr, string ehrId)
    {
        var found = new List<PatientIdentifier>();
        foreach (var system in _options.ReportedIdentifierSystems.Prepend(_options.PatientIdSystem).Distinct())
            found.AddRange((await _client.FindIdentifiers(new PatientIdentifier(cdr.EhrIdSystem, ehrId), system))
                .Select(value => new PatientIdentifier(system, value)));
        return found;
    }

    private async Task Restore(string patientId, CdrEntry cdr, string ehrId, IReadOnlyList<PatientIdentifier> old)
    {
        try
        {
            var key = new PatientIdentifier(cdr.EhrIdSystem, ehrId);
            await _client.Feed(key, [key, .. old]);
        }
        catch (PixException ex)
        {
            _logger.LogError(ex, "The PIX manager may be left with contradicting identifiers of patient {PatientId} for "
                + "its EHR in CDR '{CdrId}'. Lookups for this patient can fail until that record is corrected there",
                patientId, cdr.Id);
        }
    }

    private async Task<string?> FindEhrId(
        string patientId, IReadOnlyList<PatientIdentifier> identifiers, CdrEntry cdr) =>
        await FindByPatientId(patientId, cdr) ?? await FindByReportedIdentifiers(patientId, identifiers, cdr);

    private Task<string?> FindByPatientId(string patientId, CdrEntry cdr) =>
        _client.FindIdentifier(new PatientIdentifier(_options.PatientIdSystem, patientId), cdr.EhrIdSystem);

    /// <summary>
    /// The copy on the patient, for an EHR that the PIX manager doesn't know. If it does know the EHR, but not for this
    /// patient, then this one was probably copied from the patient that the EHR belongs to.
    /// </summary>
    private async Task<string?> FindUnreported(
        string patientId, IReadOnlyList<PatientIdentifier> identifiers, CdrEntry cdr)
    {
        var ehrId = LocalPixManager.EhrIdOf(identifiers, cdr);
        if (ehrId != null
            && await _client.Knows(new PatientIdentifier(cdr.EhrIdSystem, ehrId), _options.PatientIdSystem))
            throw new PixException($"The EHR ID on patient {patientId} for CDR '{cdr.Id}' is not linked to this patient "
                + "in the PIX manager. Remove it from the patient if it was copied from another one");
        return ehrId;
    }

    private async Task<string?> FindByReportedIdentifiers(
        string patientId, IReadOnlyList<PatientIdentifier> identifiers, CdrEntry cdr)
    {
        var ehrIds = new HashSet<string>();
        foreach (var identifier in Reported(identifiers))
        {
            var ehrId = await _client.FindIdentifier(identifier, cdr.EhrIdSystem);
            if (ehrId != null)
                ehrIds.Add(ehrId);
        }
        if (ehrIds.Count > 1)
            throw new PixException(
                $"The identifiers of patient {patientId} belong to different EHRs in CDR '{cdr.Id}'");
        return ehrIds.SingleOrDefault();
    }

    private async Task Report(
        string patientId, IReadOnlyList<PatientIdentifier> identifiers, CdrEntry cdr, string ehrId)
    {
        var key = new PatientIdentifier(cdr.EhrIdSystem, ehrId);
        await _client.Feed(key,
            [key, new PatientIdentifier(_options.PatientIdSystem, patientId), .. Reported(identifiers)]);
        _logger.LogInformation("Reported the EHR of patient {PatientId} in CDR '{CdrId}' to the PIX manager",
            patientId, cdr.Id);
    }

    private IEnumerable<PatientIdentifier> Reported(IEnumerable<PatientIdentifier> identifiers) => identifiers
        .Where(id => !string.IsNullOrWhiteSpace(id.Value)
            && id.System != null
            && _options.ReportedIdentifierSystems.Contains(id.System))
        .Select(id => new PatientIdentifier(id.System, id.Value))
        .Distinct();
}
