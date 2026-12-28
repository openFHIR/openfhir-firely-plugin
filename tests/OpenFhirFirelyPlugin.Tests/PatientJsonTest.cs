using System.Text.Json.Nodes;
using OpenFhirFirelyPlugin.Patient;
using OpenFhirFirelyPlugin.Pix;
using Xunit;

namespace OpenFhirFirelyPlugin.Tests;

public class PatientJsonTest
{
    private const string Local =
        """{"system":"http://openehr.org/NamingSystem/ehr-id","value":"ehr-1","assigner":{"display":"local"}}""";
    private const string Cloud =
        """{"system":"http://openehr.org/NamingSystem/ehr-id","value":"ehr-2","assigner":{"display":"cloud"}}""";

    private static PatientIdentifier EhrId(string cdr, string value) =>
        new("http://openehr.org/NamingSystem/ehr-id", value, cdr);

    [Theory]
    [InlineData("""{"resourceType":"Patient"}""", "")]
    [InlineData("""{"resourceType":"Patient","identifier":[{"system":"urn:x","value":"1"},{"value":"2"}]}""",
        """{"system":"urn:x","value":"1"},{"value":"2"},""")]
    public void AddsTheEhrIdOfEveryCdr(string patient, string existing)
    {
        var json = JsonNode.Parse(patient)!;
        PatientJson.SetEhrIds(json, [new("urn:x", "1"), EhrId("local", "ehr-1"), EhrId("cloud", "ehr-2")]);
        Assert.Equal($"[{existing}{Local},{Cloud}]", json["identifier"]!.ToJsonString());
    }

    [Fact]
    public void RemovesEhrIdsThatWereNotSaved()
    {
        var json = JsonNode.Parse($$"""{"identifier":[{{Local.Replace("ehr-1", "old")}},{{Cloud}}]}""")!;
        PatientJson.SetEhrIds(json, [EhrId("cloud", "ehr-2"), EhrId("local", "ehr-1")]);
        Assert.Equal($"[{Cloud},{Local}]", json["identifier"]!.ToJsonString());
    }

    [Fact]
    public void LeavesThePatientAloneWithoutEhrs()
    {
        var json = JsonNode.Parse("""{"resourceType":"Patient"}""")!;
        PatientJson.SetEhrIds(json, []);
        Assert.Equal("""{"resourceType":"Patient"}""", json.ToJsonString());
    }
}
