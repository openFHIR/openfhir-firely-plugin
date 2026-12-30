using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenFhirFirelyPlugin.Configuration;
using OpenFhirFirelyPlugin.OpenEhr;
using OpenFhirFirelyPlugin.Pix;
using Xunit;

namespace OpenFhirFirelyPlugin.Tests;

/// <summary>One stub HTTP server plays two CDRs (/a, /b) and the PIX manager (/pix).</summary>
public sealed class PixmPixManagerTest : IDisposable
{
    private const string EhrIdSystem = "http://openehr.org/NamingSystem/ehr-id";
    private const string FirelyId = "urn:test:firely-patient-id";
    private const string Bsn = "http://fhir.nl/fhir/NamingSystem/bsn";
    private const string BsnValue = "999990019";
    private const string CorrectedBsnValue = "999990020";

    private readonly HttpListener _server = new();
    private readonly string _base;
    private readonly string _cdrsFile = Path.GetTempFileName();
    private readonly CapturingLoggerProvider _logs = new();

    /// <summary>The PIX manager's records: feed key to the identifiers fed under it.</summary>
    private readonly Dictionary<string, List<string>> _pixRecords = new();
    private readonly List<string?> _authorizations = [];
    private int _ehrsCreated;
    /// <summary>Overrides the PIX manager's answers: status and body.</summary>
    private int? _pixStatus;
    private string _pixBody = "";
    private bool _feedDown;
    /// <summary>Feeds under a key that ends in this are stored, but answered with an error.</summary>
    private string? _unansweredFeed;
    /// <summary>The PIX manager stops accepting feeds after this many.</summary>
    private int _feedsLeft = int.MaxValue;
    private bool _cdrBDown;

    private readonly PatientStore _patients = new();
    private readonly PixOptions _options;
    private readonly CdrEntry _cdrA;
    private readonly CdrEntry _cdrB;
    private readonly IPixManager _manager;

    public PixmPixManagerTest()
    {
        _base = $"http://127.0.0.1:{FreePort()}";
        _server.Prefixes.Add(_base + "/");
        _server.Start();
        _ = Serve();

        File.WriteAllText(_cdrsFile, $"""
            - id: a
              baseUrl: {_base}/a/rest
            - id: b
              baseUrl: {_base}/b/rest/
              ehrIdSystem: urn:test:cdr-b
            """);
        _cdrA = Registry().ResolveEntry("a");
        _cdrB = Registry().ResolveEntry("b");

        _patients.Add("123", new(Bsn, BsnValue), new("urn:test:not-reported", "private"));
        _options = new PixOptions
        {
            Mode = PixMode.Pixm,
            BaseUrl = _base + "/pix/fhir/",
            PatientIdSystem = FirelyId,
            ReportedIdentifierSystems = [Bsn],
            Timeout = TimeSpan.FromSeconds(2)
        };
        _manager = Manager();
    }

    public void Dispose()
    {
        _server.Close();
        File.Delete(_cdrsFile);
    }

    // ---------------------------------------------------------------- lookup

    [Fact]
    public async Task UnknownPatientHasNoEhr() => Assert.Null(await _manager.ResolveEhrId("123", _cdrA));

    [Fact]
    public async Task KnownPatientWithoutEhrInThisCdrHasNoEhr()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        Assert.Null(await _manager.ResolveEhrId("123", _cdrB));
    }

    [Fact]
    public async Task PixManagerWinsOverTheCopyOnThePatient()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        await _patients.SaveEhrId("123", new EhrLink("a", "stale"));
        Assert.Equal("ehr-1", await _manager.ResolveEhrId("123", _cdrA));
    }

    [Theory]
    [InlineData(302)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(409)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task FailedLookupIsNeverTakenForNoEhr(int status)
    {
        _pixStatus = status;
        await Assert.ThrowsAsync<PixException>(() => _manager.ResolveEhrId("123", _cdrA));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>404 Not Found</html>")]
    [InlineData("""{"resourceType":"OperationOutcome","issue":[{"severity":"error","code":"processing"}]}""")]
    public async Task NotFoundFromSomethingOtherThanThePixManagerIsAnError(string body)
    {
        _pixStatus = 404;
        _pixBody = body;
        await Assert.ThrowsAsync<PixException>(() => _manager.ResolveEhrId("123", _cdrA));
    }

    [Theory]
    [InlineData("<html>login</html>")]
    [InlineData("[]")]
    [InlineData("""{"resourceType":"Bundle"}""")]
    [InlineData("""{"resourceType":"Parameters","parameter":[{"name":"targetIdentifier","valueIdentifier":{"value":"1"}}]}""")]
    [InlineData("""{"resourceType":"Parameters","parameter":[{"name":"targetIdentifier","valueIdentifier":{"system":"urn:test:cdr-b","value":""}}]}""")]
    public async Task OkWithoutUsableParametersIsAnError(string body)
    {
        _pixStatus = 200;
        _pixBody = body;
        await Assert.ThrowsAsync<PixException>(() => _manager.ResolveEhrId("123", _cdrB));
    }

    [Fact]
    public async Task TwoEhrsInOneCdrIsAnError()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        _pixRecords.Values.Single().Add(_cdrA.EhrIdSystem + "|another");
        await Assert.ThrowsAsync<PixException>(() => _manager.ResolveEhrId("123", _cdrA));
    }

    [Fact]
    public async Task UnreachablePixManagerIsAnErrorThatNamesNoIdentifiers()
    {
        _server.Stop();
        var ex = await Assert.ThrowsAsync<PixException>(() => _manager.ResolveEhrId("123", _cdrA));
        Assert.DoesNotContain("123", ex.Message);
    }

    // ---------------------------------------------------------------- provisioning

    [Fact]
    public async Task NewEhrsAreReportedPerCdrAndCopiedToThePatient()
    {
        var links = await _manager.ProvisionEhrs("123", [_cdrA, _cdrB]);

        Assert.Equal([new EhrLink("a", "ehr-1"), new EhrLink("b", "ehr-2")], links);
        Assert.Equal(2, _pixRecords.Count);
        // cdr a has the default EHR ID system, cdr b a configured one
        Assert.Equal([_base + "/a/rest/openehr/ehr-id|ehr-1", FirelyId + "|123", Bsn + "|" + BsnValue],
            _pixRecords[_base + "/a/rest/openehr/ehr-id|ehr-1"]);
        Assert.Equal(["urn:test:cdr-b|ehr-2", FirelyId + "|123", Bsn + "|" + BsnValue],
            _pixRecords["urn:test:cdr-b|ehr-2"]);
        Assert.Equal(["a:ehr-1", "b:ehr-2"], Copies("123"));
        Assert.Equal("ehr-2", await _manager.ResolveEhrId("123", _cdrB));
    }

    [Fact]
    public async Task NothingIsReportedWhenOneCdrFails()
    {
        _cdrBDown = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.ProvisionEhrs("123", [_cdrA, _cdrB]));
        Assert.Empty(_pixRecords);
    }

    [Fact]
    public async Task RetryAfterAFailedReportReusesTheEhr()
    {
        _feedDown = true;
        await Assert.ThrowsAsync<PixException>(() => _manager.ProvisionEhrs("123", [_cdrA]));
        _feedDown = false;

        Assert.Null(await _manager.ResolveEhrId("123", _cdrA));
        Assert.Equal("ehr-1", await _manager.EnsureEhr("123", _cdrA));
        Assert.Equal(1, _ehrsCreated);
        Assert.Equal("ehr-1", await _manager.ResolveEhrId("123", _cdrA));
    }

    [Fact]
    public async Task NoEhrIsCreatedWhileThePixManagerIsDown()
    {
        _pixStatus = 503;
        await Assert.ThrowsAsync<PixException>(() => _manager.ProvisionEhrs("123", [_cdrA]));
        await Assert.ThrowsAsync<PixException>(() => _manager.EnsureEhr("123", _cdrA));
        Assert.Equal(0, _ehrsCreated);
        Assert.Empty(Copies("123"));
    }

    [Fact]
    public async Task NoEhrIsCreatedForAPatientThatDoesNotExist()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.EnsureEhr("nobody", _cdrA));
        Assert.Equal(0, _ehrsCreated);
    }

    [Fact]
    public async Task PersonRegisteredTwiceKeepsOneEhr()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        _patients.Add("456", new PatientIdentifier(Bsn, BsnValue));

        Assert.Equal("ehr-1", (await _manager.ProvisionEhrs("456", [_cdrA])).Single().EhrId);
        Assert.Equal(1, _ehrsCreated);
        Assert.Equal(["a:ehr-1"], Copies("456"));
        // the second report replaced the first one's patient id; its other identifiers still lead to the EHR
        Assert.Equal("ehr-1", await _manager.ResolveEhrId("123", _cdrA));
    }

    [Fact]
    public async Task NewPatientNeverGetsTheEhrOfThePatientItWasCopiedFrom()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        _patients.Add("456", new(Bsn, CorrectedBsnValue), new(EhrIdSystem, "ehr-1", "a"));

        Assert.Equal("ehr-2", (await _manager.ProvisionEhrs("456", [_cdrA])).Single().EhrId);

        Assert.Equal(["a:ehr-2"], Copies("456"));
        Assert.Equal("ehr-1", await _manager.ResolveEhrId("123", _cdrA));
    }

    [Fact]
    public async Task NewPatientLosesEveryEhrIdItWasSentWith()
    {
        // the original predates the PIX manager, so nobody can tell later that its EHR ID was copied
        _patients.Add("456", new(Bsn, CorrectedBsnValue), new(EhrIdSystem, "original-b", "b"));

        await _manager.ProvisionEhrs("456", [_cdrA]);

        Assert.Equal(["a:ehr-1"], Copies("456"));
        Assert.Equal("ehr-2", await _manager.EnsureEhr("456", _cdrB));
    }

    [Fact]
    public async Task DataOfACopiedPatientIsNotStoredInTheEhrOfTheOriginal()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        var reported = _pixRecords.Values.Single();
        // created with PUT or in a bundle, so it still has the EHR ID it was copied with
        _patients.Add("456", new(Bsn, CorrectedBsnValue), new(EhrIdSystem, "ehr-1", "a"));

        await Assert.ThrowsAsync<PixException>(() => _manager.EnsureEhr("456", _cdrA));

        Assert.Same(reported, _pixRecords.Values.Single());
        Assert.Equal(1, _ehrsCreated);
    }

    [Fact]
    public async Task EhrFoundByAReportedIdentifierIsLinkedWhenDataIsStored()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        // created in a bundle, so without an EHR
        _patients.Add("456", new PatientIdentifier(Bsn, BsnValue));

        Assert.Equal("ehr-1", await _manager.EnsureEhr("456", _cdrA));

        Assert.Equal(["a:ehr-1"], Copies("456"));
        await _manager.OnPatientUpdated("456", [new(Bsn, CorrectedBsnValue)]);
        Assert.Contains(Bsn + "|" + CorrectedBsnValue, _pixRecords.Values.Single());
    }

    // ---------------------------------------------------------------- updates

    [Fact]
    public async Task CorrectedIdentifierIsReportedForEveryEhr()
    {
        await _manager.ProvisionEhrs("123", [_cdrA, _cdrB]);

        await _manager.OnPatientUpdated("123", [new(Bsn, CorrectedBsnValue)]);

        Assert.Equal(2, _pixRecords.Count);
        Assert.All(_pixRecords.Values, ids => Assert.Contains(Bsn + "|" + CorrectedBsnValue, ids));
        Assert.All(_pixRecords.Values, ids => Assert.DoesNotContain(Bsn + "|" + BsnValue, ids));
        Assert.Equal("ehr-1", await _manager.ResolveEhrId("123", _cdrA));
        Assert.Equal("ehr-2", await _manager.ResolveEhrId("123", _cdrB));
    }

    [Theory]
    [InlineData("ehr-1")]
    [InlineData("ehr-2")]
    public async Task FailedReportRestoresTheOldIdentifiersOfEveryEhr(string unanswered)
    {
        await _manager.ProvisionEhrs("123", [_cdrA, _cdrB]);
        var reported = Records();
        // the update is saved before it is reported
        _patients.Add("123", new PatientIdentifier(Bsn, CorrectedBsnValue));
        var saved = (await _patients.ReadIdentifiers("123"))!;

        // repeating the update can fail too, when Firely no longer has the old identifiers
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _unansweredFeed = unanswered;
            await Assert.ThrowsAsync<PixException>(() => _manager.OnPatientUpdated("123", saved));
            Assert.Equal(reported, Records());
            Assert.Equal("ehr-1", await _manager.ResolveEhrId("123", _cdrA));
        }

        _unansweredFeed = null;
        await _manager.OnPatientUpdated("123", saved);
        Assert.All(_pixRecords.Values, ids => Assert.Contains(Bsn + "|" + CorrectedBsnValue, ids));
    }

    [Fact]
    public async Task RestoringKeepsTheEhrOfAnotherRegistrationAsItWas()
    {
        // one person, registered twice: 123 with a wrong number and an EHR in a, 456 with the right one and an EHR in b
        await _manager.ProvisionEhrs("123", [_cdrA]);
        _patients.Add("456", new PatientIdentifier(Bsn, CorrectedBsnValue));
        await _manager.ProvisionEhrs("456", [_cdrB]);
        var reported = Records();

        _unansweredFeed = "ehr-2";
        await Assert.ThrowsAsync<PixException>(
            () => _manager.OnPatientUpdated("123", [new(Bsn, CorrectedBsnValue)]));

        Assert.Equal(reported, Records());
    }

    [Fact]
    public async Task EhrCreatedAfterAFailedCorrectionDoesNotContradictTheOthers()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        _patients.Add("123", new PatientIdentifier(Bsn, CorrectedBsnValue));
        var saved = (await _patients.ReadIdentifiers("123"))!;
        _feedDown = true;
        await Assert.ThrowsAsync<PixException>(() => _manager.OnPatientUpdated("123", saved));

        // the correction can't be reported yet, so there must be no new EHR either
        await Assert.ThrowsAsync<PixException>(() => _manager.EnsureEhr("123", _cdrB));
        Assert.Equal(1, _ehrsCreated);

        // data is stored before the client repeats the update
        _feedDown = false;
        Assert.Equal("ehr-2", await _manager.EnsureEhr("123", _cdrB));

        Assert.Equal("ehr-1", await _manager.ResolveEhrId("123", _cdrA));
        Assert.All(_pixRecords.Values, ids => Assert.Contains(Bsn + "|" + CorrectedBsnValue, ids));
    }

    [Fact]
    public async Task TheFirstFailureIsReportedWhenTheOldIdentifiersCannotBeRestored()
    {
        await _manager.ProvisionEhrs("123", [_cdrA, _cdrB]);
        _feedsLeft = 1; // the second report gets a 503, and restoring gets 502s

        var ex = await Assert.ThrowsAsync<PixException>(
            () => _manager.OnPatientUpdated("123", [new(Bsn, CorrectedBsnValue)]));

        Assert.Equal("PIX manager feed failed with status 503", ex.Message);
        foreach (var cdr in new[] { "a", "b" })
            Assert.Contains(_logs.Messages, message => message.Contains($"patient 123 for its EHR in CDR '{cdr}'"));
        Assert.All(_logs.Messages, message => Assert.DoesNotContain(BsnValue, message));
        Assert.All(_logs.Messages, message => Assert.DoesNotContain(CorrectedBsnValue, message));
    }

    [Fact]
    public async Task UpdateFailsWhenThePixManagerIsDownAndCanBeRepeated()
    {
        await _manager.ProvisionEhrs("123", [_cdrA]);
        // the update is saved before it is reported
        _patients.Add("123", new PatientIdentifier(Bsn, CorrectedBsnValue));
        var saved = (await _patients.ReadIdentifiers("123"))!;

        _feedDown = true;
        await Assert.ThrowsAsync<PixException>(() => _manager.OnPatientUpdated("123", saved));
        _feedDown = false;
        await _manager.OnPatientUpdated("123", saved);

        Assert.Contains(Bsn + "|" + CorrectedBsnValue, _pixRecords.Values.Single());
    }

    [Fact]
    public async Task UpdateOfAPatientWithoutAnEhrReportsNothing()
    {
        await _manager.OnPatientUpdated("123", [new(Bsn, CorrectedBsnValue)]);
        Assert.Empty(_pixRecords);
        Assert.Equal(0, _ehrsCreated);
    }

    // ---------------------------------------------------------------- privacy

    [Fact]
    public async Task NoIdentifierValueIsLoggedOrTraced()
    {
        var urls = new ConcurrentBag<string>();
        using var tracing = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
        {
            if (listener.Name == "HttpHandlerDiagnosticListener")
                listener.Subscribe(new Observer<KeyValuePair<string, object?>>(e =>
                    urls.Add((e.Value?.GetType().GetProperty("Request")?.GetValue(e.Value) as HttpRequestMessage)
                        ?.RequestUri?.OriginalString ?? "")));
        }));

        await _manager.ProvisionEhrs("123", [_cdrA]);
        await _manager.OnPatientUpdated("123", [new(Bsn, CorrectedBsnValue)]);
        _server.Stop();
        await Assert.ThrowsAsync<PixException>(() => _manager.ResolveEhrId("123", _cdrA));

        // the calls to the CDR show that both would have caught it
        Assert.Contains(_logs.Messages, message => message.Contains(_base + "/a/rest"));
        Assert.Contains(urls, url => url.StartsWith(_base + "/a/rest"));
        Assert.DoesNotContain(urls, url => url.StartsWith(_base + "/pix"));
        Assert.All(_logs.Messages, message =>
        {
            Assert.DoesNotContain(BsnValue, message);
            Assert.DoesNotContain(CorrectedBsnValue, message);
        });
    }

    // ---------------------------------------------------------------- configuration

    [Fact]
    public async Task SendsOneClientCredentialsTokenUntilItExpires()
    {
        _options.OAuth2 = new ClientCredentialsConfig
        {
            TokenUrl = _base + "/token", ClientId = "firely", ClientSecret = "secret"
        };
        var manager = Manager();
        await manager.ResolveEhrId("123", _cdrA);
        await manager.ResolveEhrId("123", _cdrA);
        Assert.Equal(4, _authorizations.Count);
        Assert.All(_authorizations, authorization => Assert.Equal("Bearer t0ken-1", authorization));
    }

    [Fact]
    public async Task HangingTokenEndpointHoldsNobodyLongerThanTheTimeout()
    {
        using var hanging = new TcpListener(IPAddress.Loopback, 0);
        hanging.Start();
        _options.Timeout = TimeSpan.FromSeconds(1);
        _options.OAuth2 = new ClientCredentialsConfig
        {
            TokenUrl = $"http://{hanging.LocalEndpoint}/token", ClientId = "firely", ClientSecret = "secret"
        };
        var manager = Manager();

        var requests = Enumerable.Range(0, 5)
            .Select(_ => Assert.ThrowsAsync<PixException>(() => manager.ResolveEhrId("123", _cdrA)));

        // far above the timeout for slow machines, far below five timeouts in a row
        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task LocalModeIsTheDefaultAndNeverCallsAPixManager()
    {
        _options.Mode = new PixOptions().Mode;
        var local = Manager();
        Assert.IsType<LocalPixManager>(local);

        Assert.Null(await local.ResolveEhrId("123", _cdrA));
        await local.ProvisionEhrs("123", [_cdrA, _cdrB]);
        await local.OnPatientUpdated("123", [new(Bsn, CorrectedBsnValue)]);
        Assert.Equal("ehr-2", await local.EnsureEhr("123", _cdrB));
        Assert.Equal(["a:ehr-1", "b:ehr-2"], Copies("123"));
        Assert.Empty(_authorizations);
    }

    [Theory]
    [InlineData(" ", FirelyId)]
    [InlineData("http://pix/fhir", " ")]
    public void PixmModeRefusesToStartWithoutItsSettings(string baseUrl, string patientIdSystem)
    {
        _options.BaseUrl = baseUrl;
        _options.PatientIdSystem = patientIdSystem;
        Assert.Throws<InvalidOperationException>(() => Manager());
    }

    // ---------------------------------------------------------------- fixture

    private IPixManager Manager() => new ServiceCollection()
        .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs))
        .AddHttpClient()
        .AddSingleton<IPatientStore>(_patients)
        .AddSingleton(Registry())
        .AddPixManager(_options, NullLogger.Instance)
        .BuildServiceProvider()
        .GetRequiredService<IPixManager>();

    private OpenEhrCdrRegistry Registry() => new(
        new OpenEhrCdrFileLoader(Options.Create(new InterceptorOptions { CdrsConfigFile = _cdrsFile }),
            NullLogger<OpenEhrCdrFileLoader>.Instance),
        null!,
        NullLogger<OpenEhrCdrRegistry>.Instance);

    private IEnumerable<string> Copies(string patientId) => _patients.Patients[patientId]
        .Where(id => id.System == EhrIdSystem).Select(id => $"{id.AssignerDisplay}:{id.Value}");

    /// <summary>What the PIX manager has now, one line per record.</summary>
    private List<string> Records() => _pixRecords
        .Select(record => record.Key + ": " + string.Join(", ", record.Value)).Order().ToList();

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task Serve()
    {
        while (true)
        {
            HttpListenerContext context;
            try { context = await _server.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }

            var (status, body) = Answer(context);
            context.Response.StatusCode = status;
            if (status == 302)
                context.Response.RedirectLocation = _base + "/login";
            context.Response.Close(Encoding.UTF8.GetBytes(body), willBlock: false);
        }
    }

    private (int Status, string Body) Answer(HttpListenerContext context)
    {
        var request = context.Request;
        var path = request.Url!.AbsolutePath;
        if (path == "/token")
            return (200, $$"""{"access_token":"t0ken-{{++_tokensIssued}}","expires_in":300}""");
        if (path == "/login")
            return (200, """{"resourceType":"Parameters"}""");
        if (path.EndsWith("/openehr/v1/ehr"))
        {
            if (path.StartsWith("/b/") && _cdrBDown)
                return (503, "");
            context.Response.Headers["Location"] = $"{_base}{path}/ehr-{++_ehrsCreated}";
            return (201, "");
        }

        _authorizations.Add(request.Headers["Authorization"]);
        if (_pixStatus != null)
            return (_pixStatus.Value, _pixBody);
        var query = HttpUtility.ParseQueryString(request.Url.Query);
        if (request.HttpMethod == "PUT" && path == "/pix/fhir/Patient")
        {
            if (_feedDown)
                return (503, "");
            if (_feedsLeft-- <= 0)
                return (_feedsLeft == -1 ? 503 : 502, "");
            using var patient = JsonDocument.Parse(request.InputStream);
            _pixRecords[query["identifier"]!] = patient.RootElement.GetProperty("identifier").EnumerateArray()
                .Select(id => id.GetProperty("system").GetString() + "|" + id.GetProperty("value").GetString())
                .ToList();
            return (_unansweredFeed != null && query["identifier"]!.EndsWith(_unansweredFeed) ? 503 : 201, "");
        }
        return path == "/pix/fhir/Patient/$ihe-pix"
            ? PixQuery(query["sourceIdentifier"]!, query["targetSystem"]!)
            : (404, "");
    }

    private int _tokensIssued;

    private (int, string) PixQuery(string source, string targetSystem)
    {
        var known = _pixRecords.Values.Where(ids => ids.Contains(source)).SelectMany(ids => ids).ToList();
        if (known.Count == 0)
            return (404, """{"resourceType":"OperationOutcome","issue":[{"severity":"error","code":"not-found"}]}""");
        // Two values of a number that a person has only one of: these records can't be one person
        if (known.Where(token => token.StartsWith(Bsn + "|")).Distinct().Count() > 1)
            return (409, "");
        var targets = known.Where(token => token.StartsWith(targetSystem + "|")).Select(object (token) => new
        {
            name = "targetIdentifier",
            valueIdentifier = new { system = targetSystem, value = token[(targetSystem.Length + 1)..] }
        });
        object targetId = new { name = "targetId", valueReference = new { reference = "Patient/1" } };
        return (200, JsonSerializer.Serialize(new { resourceType = "Parameters", parameter = targets.Prepend(targetId) }));
    }

    private sealed class PatientStore : IPatientStore
    {
        public Dictionary<string, List<PatientIdentifier>> Patients { get; } = new();

        public void Add(string id, params PatientIdentifier[] identifiers) => Patients[id] = [.. identifiers];

        public Task<IReadOnlyList<PatientIdentifier>?> ReadIdentifiers(string patientId) =>
            Task.FromResult<IReadOnlyList<PatientIdentifier>?>(Patients.GetValueOrDefault(patientId)?.ToList());

        public Task RemoveEhrIds(string patientId)
        {
            Patients[patientId].RemoveAll(id => id.System == EhrIdSystem);
            return Task.CompletedTask;
        }

        public Task SaveEhrId(string patientId, EhrLink link)
        {
            Patients[patientId].RemoveAll(id => id.IsEhrIdIn(link.CdrId));
            Patients[patientId].Add(new PatientIdentifier(EhrIdSystem, link.EhrId, link.CdrId));
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        public ConcurrentBag<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            Messages.Add(state.ToString() ?? "");
            return null;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception) + exception);

        public void Dispose() { }
    }

    private sealed class Observer<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
