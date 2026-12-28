namespace OpenFhirFirelyPlugin.Pix;

/// <summary>What linking a patient to an EHR needs of a Patient.identifier, in any FHIR version.</summary>
public sealed record PatientIdentifier(string? System, string? Value, string? AssignerDisplay = null)
{
    /// <summary>True for the copy of an EHR ID that the plugin keeps on the Patient, one per CDR.</summary>
    public bool IsEhrIdIn(string cdrId) => IsEhrId && AssignerDisplay == cdrId;

    public bool IsEhrId => System == Constants.EhrIdSystem;
}

/// <summary>
/// The Patients in this Firely Server. Free of Firely types, so that the PIX managers can be tested without
/// Firely's libraries.
/// </summary>
public interface IPatientStore
{
    /// <summary>The identifiers of a Patient, or null if there is no such Patient.</summary>
    Task<IReadOnlyList<PatientIdentifier>?> ReadIdentifiers(string patientId);

    /// <summary>Saves an EHR ID on a Patient, replacing the one it had for the same CDR.</summary>
    Task SaveEhrId(string patientId, EhrLink link);

    /// <summary>Removes the EHR IDs of all CDRs from a Patient.</summary>
    Task RemoveEhrIds(string patientId);
}
