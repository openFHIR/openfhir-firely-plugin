using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenFhirFirelyPlugin.Patient;
using Vonk.Core.Context;
using Vonk.Core.Pluggability;

namespace OpenFhirFirelyPlugin.Plugin;

/// <summary>
/// Sits after Firely's batch (3110) and transaction (3120) handling, so that it also sees Patients updated in a
/// bundle, and before the update, patch and conditional update themselves (4430 and up).
/// </summary>
[VonkConfiguration(order: 4425)]
public static class PatientUpdateConfiguration
{
    public static IServiceCollection ConfigureServices(IServiceCollection services)
    {
        services.TryAddScoped<PatientUpdatedHandler>();
        return services;
    }

    public static IApplicationBuilder Configure(IApplicationBuilder app)
    {
        // 200 only: a 201 is a Patient created with PUT or in a bundle, which has no EHR to report yet
        app.OnInteraction(VonkInteraction.all_update)
           .AndResourceTypes("Patient")
           .AndStatusCodes(200)
           .PostHandleAsyncWith<PatientUpdatedHandler>((handler, context) => handler.OnPatientUpdated(context));

        return app;
    }
}
