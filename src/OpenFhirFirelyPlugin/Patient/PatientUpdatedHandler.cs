using Microsoft.Extensions.Logging;
using OpenFhirFirelyPlugin.Pix;
using Vonk.Core.Context;

namespace OpenFhirFirelyPlugin.Patient;

/// <summary>Keeps a central PIX manager in step with the identifiers of updated Patients.</summary>
public class PatientUpdatedHandler
{
    private readonly IPixManager _pixManager;
    private readonly ILogger<PatientUpdatedHandler> _logger;

    public PatientUpdatedHandler(IPixManager pixManager, ILogger<PatientUpdatedHandler> logger)
    {
        _pixManager = pixManager;
        _logger = logger;
    }

    /// <summary>
    /// Runs after Firely saved the update, which can't be undone here. If the PIX manager can't be told, the client
    /// gets an error and has to repeat the update.
    /// </summary>
    public async Task OnPatientUpdated(IVonkContext context)
    {
        var response = context.Response;
        var patient = response.Payload;
        if (patient == null)
            return;

        try
        {
            await _pixManager.OnPatientUpdated(patient.Id, VonkPatientStore.IdentifiersOf(patient));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The update of patient {PatientId} could not be reported to the PIX manager",
                patient.Id);
            response.HttpResult = 500;
            response.Payload = null;
            response.Outcome.AddIssue(VonkIssue.PROCESSING_ERROR,
                $"The update of patient {patient.Id} could not be reported to the PIX manager. Repeat it. {ex.Message}");
        }
    }
}
