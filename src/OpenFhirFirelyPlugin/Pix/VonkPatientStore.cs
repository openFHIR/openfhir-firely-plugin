using Hl7.Fhir.ElementModel;
using Microsoft.AspNetCore.Http;
using Vonk.Core.Common;
using Vonk.Core.Context;
using Vonk.Core.Context.Http;
using Vonk.Core.ElementModel;
using Vonk.Core.Repository;

namespace OpenFhirFirelyPlugin.Pix;

/// <summary>
/// Reads and updates Patients through <see cref="ISourceNode"/>, which is the same for every FHIR version.
/// </summary>
public class VonkPatientStore : IPatientStore
{
    private readonly ISearchRepository _searchRepository;
    private readonly IResourceChangeRepository _changeRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public VonkPatientStore(
        ISearchRepository searchRepository,
        IResourceChangeRepository changeRepository,
        IHttpContextAccessor httpContextAccessor)
    {
        _searchRepository = searchRepository;
        _changeRepository = changeRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<IReadOnlyList<PatientIdentifier>?> ReadIdentifiers(string patientId)
    {
        var patient = await Find(patientId);
        return patient == null ? null : IdentifiersOf(patient);
    }

    public async Task SaveEhrId(string patientId, EhrLink link)
    {
        var original = await FindExisting(patientId);
        await Save(original, WithoutIdentifiers(original, identifier => identifier.IsEhrIdIn(link.CdrId))
            .ForceAdd("Patient", SourceNode.Node("identifier",
                SourceNode.Valued("system", Constants.EhrIdSystem),
                SourceNode.Valued("value", link.EhrId),
                SourceNode.Node("assigner",
                    SourceNode.Valued("display", link.CdrId)))));
    }

    public async Task RemoveEhrIds(string patientId)
    {
        var original = await FindExisting(patientId);
        await Save(original, WithoutIdentifiers(original, identifier => identifier.IsEhrId));
    }

    private static ISourceNode WithoutIdentifiers(ISourceNode patient, Func<PatientIdentifier, bool> removed)
    {
        var locations = patient.Children("identifier")
            .Where(node => removed(ToIdentifier(node)))
            .Select(node => node.Location)
            .ToArray();
        return locations.Length == 0 ? patient : patient.Patch(locations, _ => null!).RemoveEmptyNodes();
    }

    // Without the versionId, so that Vonk assigns a new one
    private Task Save(IResource original, ISourceNode updated) => _changeRepository.Update(
        original.Key(), updated.Remove("Patient.meta.versionId").ToIResource(original.InformationModel));

    private async Task<IResource> FindExisting(string patientId) => await Find(patientId)
        ?? throw new InvalidOperationException($"Patient {patientId} not found for EHR provisioning");

    public static IReadOnlyList<PatientIdentifier> IdentifiersOf(ISourceNode patient) =>
        patient.Children("identifier").Select(ToIdentifier).ToList();

    private static PatientIdentifier ToIdentifier(ISourceNode node) => new(
        node.ChildString("system"),
        node.ChildString("value"),
        node.Child("assigner")?.ChildString("display"));

    private async Task<IResource?> Find(string patientId)
    {
        var context = _httpContextAccessor.HttpContext?.Vonk()
            ?? throw new InvalidOperationException("Patients can only be accessed during a request");

        var searchArgs = new ArgumentCollection();
        searchArgs.AddArgument(new Argument(ArgumentSource.Internal, ArgumentNames.resourceType, "Patient"));
        searchArgs.AddArgument(new Argument(ArgumentSource.Internal, "_id", patientId));

        var options = SearchOptions.Latest(context.ServerBase, informationModel: context.InformationModel).WithFullAccess();
        var result = await _searchRepository.Search(searchArgs, options);

        return result.FirstOrDefault();
    }
}
