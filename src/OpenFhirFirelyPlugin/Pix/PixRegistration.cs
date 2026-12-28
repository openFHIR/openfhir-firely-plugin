using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenFhirFirelyPlugin.Configuration;

namespace OpenFhirFirelyPlugin.Pix;

/// <summary>Registers the <see cref="IPixManager"/> that <see cref="PixOptions.Mode"/> names.</summary>
public static class PixRegistration
{
    public static IServiceCollection AddPixManager(this IServiceCollection services, PixOptions options, ILogger logger)
    {
        services.TryAddScoped<LocalPixManager>();
        if (options.Mode == PixMode.Local)
        {
            services.TryAddScoped<IPixManager>(provider => provider.GetRequiredService<LocalPixManager>());
            return services;
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) || string.IsNullOrWhiteSpace(options.PatientIdSystem))
            throw new InvalidOperationException("OpenFhirPlugin:Interceptor:Pix:Mode 'pixm' needs "
                + "OpenFhirPlugin:Interceptor:Pix:BaseUrl and OpenFhirPlugin:Interceptor:Pix:PatientIdSystem");
        if (options.ReportedIdentifierSystems.Count == 0)
            logger.LogWarning("OpenFhirPlugin:Interceptor:Pix:ReportedIdentifierSystems is empty: nobody can find an "
                + "EHR in the PIX manager by any identifier but this server's own patient id");
        logger.LogInformation("EHR IDs are kept in the PIX manager at {BaseUrl}", options.BaseUrl);

        // PixmClient applies the configured timeout itself
        services.AddHttpClient(PixmClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // A redirected feed could be answered with a 200 without being stored
                AllowAutoRedirect = false,
                // A lookup has patient identifiers in its URL. This keeps the URL out of traces, and
                // RemoveAllLoggers keeps it out of the logs.
                ActivityHeadersPropagator = null
            })
            .RemoveAllLoggers();
        services.TryAddSingleton(options);
        // A singleton, so that the access token is reused until it expires
        services.TryAddSingleton<PixmClient>();
        services.TryAddScoped<IPixManager, PixmPixManager>();
        return services;
    }
}
