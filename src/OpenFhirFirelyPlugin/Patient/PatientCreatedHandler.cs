using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using OpenFhirFirelyPlugin.OpenEhr;
using OpenFhirFirelyPlugin.Pix;
using Vonk.Core.Common;
using Vonk.Core.Context;
using Vonk.Core.Context.Http;
using Vonk.Core.Repository;

namespace OpenFhirFirelyPlugin.Patient;

public class PatientCreatedHandler
{
    private readonly RequestDelegate _next;
    private readonly ILogger<PatientCreatedHandler> _logger;

    public PatientCreatedHandler(RequestDelegate next, ILogger<PatientCreatedHandler> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext httpContext,
        OpenEhrCdrRegistry cdrRegistry,
        IPixManager pixManager,
        IPatientStore patients,
        IResourceChangeRepository changeRepository)
    {
        // Only intercept POST to /Patient
        if (!httpContext.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) ||
            !IsPatientPath(httpContext.Request.Path))
        {
            await _next(httpContext);
            return;
        }

        // Buffer the response so we can patch it after _next
        var originalBody = httpContext.Response.Body;
        using var buffer = new MemoryStream();
        httpContext.Response.Body = buffer;

        try
        {
            await _next(httpContext);
        }
        finally
        {
            httpContext.Response.Body = originalBody;
        }

        buffer.Position = 0;

        if (httpContext.Response.StatusCode != 201)
        {
            await buffer.CopyToAsync(originalBody);
            return;
        }

        // Read the response body Vonk wrote
        var responseJson = await new StreamReader(buffer, Encoding.UTF8).ReadToEndAsync();

        JsonNode? doc;
        try { doc = JsonNode.Parse(responseJson); } catch { doc = null; }

        if (doc?["resourceType"]?.GetValue<string>() != "Patient")
        {
            await originalBody.WriteAsync(Encoding.UTF8.GetBytes(responseJson));
            return;
        }

        var patientId = doc["id"]?.GetValue<string>() ?? string.Empty;
        _logger.LogInformation("Patient {PatientId} created, provisioning EHR record", patientId);

        var vonkContext = httpContext.Vonk();
        var cdrHeader = httpContext.Request.Headers[Constants.TargetCdrHeader].ToString();
        var cdrNames = !string.IsNullOrWhiteSpace(cdrHeader)
            ? cdrHeader.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : new[] { (string?)null };

        List<CdrEntry> cdrs = [];
        try
        {
            cdrs = cdrNames.Select(cdrRegistry.ResolveEntry).DistinctBy(cdr => cdr.Id).ToList();
            await pixManager.ProvisionEhrs(patientId, cdrs);
            PatientJson.SetEhrIds(doc, await patients.ReadIdentifiers(patientId) ?? []);
        }
        catch (Exception ex)
        {
            var cdrIds = string.Join(", ", cdrs.Select(cdr => cdr.Id));
            _logger.LogError(ex,
                "EHR provisioning failed for patient {PatientId} on CDR '{CdrIds}' — attempting compensating delete",
                patientId, cdrIds);

            try
            {
                var key = new ResourceKey("Patient", patientId);
                await changeRepository.Delete(key, vonkContext.InformationModel);
            }
            catch (Exception deleteEx)
            {
                _logger.LogError(deleteEx, "Compensating delete of patient {PatientId} also failed", patientId);
            }

            // The headers still describe the Patient that was just deleted
            httpContext.Response.Headers.Remove(HeaderNames.Location);
            httpContext.Response.Headers.Remove(HeaderNames.ETag);
            httpContext.Response.Headers.Remove(HeaderNames.LastModified);
            httpContext.Response.StatusCode = 500;
            httpContext.Response.ContentType = "application/fhir+json;charset=UTF-8";
            var errorBytes = Encoding.UTF8.GetBytes(
                BuildOperationOutcomeJson($"Failed to provision EHR in CDR '{cdrIds}': {ex.Message}"));
            httpContext.Response.ContentLength = errorBytes.Length;
            await originalBody.WriteAsync(errorBytes);
            return;
        }

        var patchedBytes = Encoding.UTF8.GetBytes(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        httpContext.Response.ContentLength = patchedBytes.Length;
        await originalBody.WriteAsync(patchedBytes);
    }

    private static bool IsPatientPath(PathString path)
    {
        var segments = path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments?.Length == 1 && segments[0] == "Patient";
    }

    private static string BuildOperationOutcomeJson(string message)
    {
        var escaped = message.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
        return $"{{\"resourceType\":\"OperationOutcome\",\"issue\":[{{\"severity\":\"error\",\"code\":\"exception\",\"diagnostics\":\"{escaped}\"}}]}}";
    }
}