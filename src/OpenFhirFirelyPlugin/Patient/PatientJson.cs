using System.Text.Json.Nodes;
using OpenFhirFirelyPlugin.Pix;

namespace OpenFhirFirelyPlugin.Patient;

/// <summary>Edits a Patient in the JSON of a response.</summary>
public static class PatientJson
{
    /// <summary>
    /// Makes the EHR IDs match the ones saved on the Patient. They all have the same identifier system; the assigner
    /// tells the CDRs apart.
    /// </summary>
    public static void SetEhrIds(JsonNode patient, IEnumerable<PatientIdentifier> savedIdentifiers)
    {
        var missing = savedIdentifiers.Where(identifier => identifier.IsEhrId).ToList();
        var identifiers = patient["identifier"] as JsonArray;

        foreach (var node in identifiers?.ToList() ?? [])
        {
            var identifier = ToIdentifier(node);
            if (identifier.IsEhrId && !missing.Remove(identifier))
                identifiers!.Remove(node);
        }

        if (missing.Count > 0 && identifiers == null)
            patient["identifier"] = identifiers = new JsonArray();
        foreach (var identifier in missing)
            identifiers!.Add(new JsonObject
            {
                ["system"] = identifier.System,
                ["value"] = identifier.Value,
                ["assigner"] = new JsonObject { ["display"] = identifier.AssignerDisplay }
            });
    }

    private static PatientIdentifier ToIdentifier(JsonNode? node) => new(
        node?["system"]?.GetValue<string>(),
        node?["value"]?.GetValue<string>(),
        node?["assigner"]?["display"]?.GetValue<string>());
}
