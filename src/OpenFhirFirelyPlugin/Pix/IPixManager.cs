using OpenFhirFirelyPlugin.OpenEhr;

namespace OpenFhirFirelyPlugin.Pix;

/// <summary>The EHR that a patient has in one CDR.</summary>
public sealed record EhrLink(string CdrId, string EhrId);

/// <summary>
/// Knows which EHR a patient has in each openEHR CDR, and creates the ones that are missing.
/// <c>OpenFhirPlugin:Interceptor:Pix:Mode</c> selects the implementation, see <see cref="PixRegistration"/>.
/// </summary>
/// <remarks>Patient ids are FHIR logical ids, such as <c>123</c>.</remarks>
public interface IPixManager
{
    /// <summary>
    /// The patient's EHR ID in the given CDR. Null means that no EHR is known there. An implementation
    /// that cannot tell must throw instead, or the patient could end up with two EHRs.
    /// </summary>
    Task<string?> ResolveEhrId(string patientId, CdrEntry cdr);

    /// <summary>The patient's EHR ID in the given CDR, creating the EHR if there is none.</summary>
    Task<string> EnsureEhr(string patientId, CdrEntry cdr);

    /// <summary>Gives a new patient an EHR in each of the given CDRs, and returns them in the same order.</summary>
    Task<IReadOnlyList<EhrLink>> ProvisionEhrs(string patientId, IReadOnlyList<CdrEntry> cdrs);

    /// <summary>Called after every successful update of a Patient, with the identifiers it has now.</summary>
    Task OnPatientUpdated(string patientId, IReadOnlyList<PatientIdentifier> identifiers) => Task.CompletedTask;
}
