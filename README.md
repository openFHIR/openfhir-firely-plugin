![openfhir-logo](logo.png)

[![License: PolyForm Noncommercial](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0-blue)](LICENSE)

# openFHIR Firely Server Plugin

This project is a [Firely Server](https://fire.ly/products/firely-server/) plugin that transparently routes clinical data between FHIR clients and an openEHR Clinical Data Repository (CDR). It sits inside a standard Firely Server instance and acts as an integration layer — selectively intercepting requests that should be handled by the CDR while letting everything else pass through to Firely as normal.

The translation between FHIR and openEHR formats is handled by
[openFHIR](https://open-fhir.com/), a mapping service that converts FHIR resources to openEHR
Compositions and vice versa using configurable template-based mappings.

> This is simply a plugin designed to operate on an already running Firely Server instance. It is not intended to modify
> or customize Firely itself, but rather to make use of Firely's established plugin and middleware patterns. See "How to use it"
> section below on how you can use it within your Firely Server.

> See https://github.com/openFHIR/openfhir-hapi-interceptor if you're looking for a HAPI Interceptor.

> **openFHIR version compatibility:** Version 2.0.0+ of this plugin only works with **openFHIR >= 3.0.0**
> (it uses the `$tofhir` / `$toopenehr` FHIR operations introduced in openFHIR 3.0.0). If you need a plugin
> that works with openFHIR < 3.0.0, use an older release of this plugin (the `1.x` tags), which talks to the
> legacy `/openfhir/tofhir` and `/openfhir/toopenehr` endpoints.

## How it works

### Finding a patient's EHR

Every flow below starts by finding the EHR that the patient has in the target CDR. `Interceptor.Pix.Mode` sets where the
plugin looks:

- **`local`** (default): on the Patient in this Firely Server, which has an identifier per CDR.
- **`pixm`**: in a central patient identifier manager that supports IHE [PIXm](https://profiles.ihe.net/ITI/PIXm/). The
  plugin also reports every EHR there, so that other systems can find a patient's EHRs too.

A Patient created with a `POST` gets its EHR straight away. In `pixm` mode, a corrected patient identifier, such as a
national patient number, is reported again when the Patient is updated. See
[Patient identity](#patient-identity-interceptorpix) for the settings, and for what the PIX manager has to support.

### Storing FHIR data in openEHR

When a FHIR resource is posted with a profile that matches a configured list, the plugin
forwards it to openFHIR for conversion into an openEHR Composition, then stores it directly in the
CDR. The resource never reaches Firely's storage layer.

![Store flow](fhir_store.png)

### Querying openEHR data as FHIR

When a FHIR search request matches a configured rule, the plugin translates it to an openEHR
AQL query via openFHIR, executes it against the CDR, then converts the results back to FHIR before
returning them to the client. Again, Firely is not involved.

![Query flow](fhir_query.png)

### Serving an IPS patient summary (`$summary`)

The plugin also exposes a Firely middleware handler for the standard FHIR
`GET /fhir/Patient/{id}/$summary` operation, returning an
[International Patient Summary (IPS)](https://hl7.org/fhir/uv/ips/) Bundle gathered from the configured openEHR CDR.


![Summary flow](fhir_summary.png)

---

## How to use it

Firely Server supports loading additional functionality via plugins — assemblies dropped into a
`plugins/` directory that are picked up on startup. This project produces a DLL that is placed
into a standard Firely Server deployment — no modifications to Firely itself are required.

### Requirements

- .NET 8
- Firely Server 6.5+ (with a license allowing you to run custom plugins)
- openFHIR >= 3.0.0
- Only for `pixm` mode: a patient identifier manager that supports IHE PIXm
  (see [Patient identity](#patient-identity-interceptorpix))

### Running a whole stack with Docker Compose

A [`docker-compose.yml`](docker-compose.yml) is provided that wires Firely Server together with EHRbase and its
PostgreSQL database. The `appsettings.json` is mounted as Firely Server's configuration file. The `cdrs.yml` is mounted at the
path referenced by `OpenFhirPlugin.Interceptor.CdrsConfigFile` in `appsettings.json`.

First build the plugin to populate the `plugins/` directory:

```bash
dotnet build -c Release
```

Then start the stack (no Docker build step needed — Firely Server is pulled as a pre-built image):

```bash
docker compose up
```

> You either need to include an openFHIR container in the docker-compose or configure your sandbox access.

### Running tests

```bash
dotnet test          # unit tests (openFHIR and PIX manager clients, PIX rules)
tests/test.sh        # full E2E: Firely + openFHIR + EHRbase stack + Postman collection via newman
```

`tests/test.sh` then restarts Firely with `Pix:Mode` `pixm` against a mock PIX manager
([`tests/pix-manager-mock.py`](tests/pix-manager-mock.py)).

---

## Configuration

You need to configure the connected openEHR CDRs along with your openFHIR instance.

The following configuration options are available (see the example in [`appsettings.json`](appsettings.json)):

### CDR registry (`CdrsConfigFile`)

The plugin can target multiple openEHR CDRs. The registry is defined in a separate YAML file
whose path is set via `OpenFhirPlugin.Interceptor.CdrsConfigFile`.

The file is re-read on every request — no restart is required when CDR entries are added or changed.

**`cdrs.yml` format:**

```yaml
- id: local                            # unique identifier, used in X-OpenEhrCdr header
  name: EHRbase (local)               # human-readable label (informational only)
  baseUrl: http://ehrbase:8080/ehrbase/rest  # base REST URL of the CDR
  authMethod: basic                   # none | basic | oauth2
  basicAuth:
    username: ehrbase-user
    password: secret

- id: remote
  name: Cadasto
  baseUrl: https://cadasto.example.com
  authMethod: oauth2
  oauth2:
    tokenUrl: https://auth.example.com/token
    clientId: my-client
    clientSecret: my-secret
    scope: openid profile              # optional, space-separated
    authMethod: body                   # body (default) or basic — how credentials are sent to the token endpoint
    extraParams:                       # optional extra key/value pairs added to the token request body
      audience: cadasto-api
```

**CDR entry fields:**

| Field | Required | Description |
|---|---|---|
| `id` | yes | Unique identifier matched against the `X-OpenEhrCdr` request header |
| `name` | no | Human-readable label, used only in logs |
| `baseUrl` | yes | Base REST URL of the CDR (no trailing slash) |
| `authMethod` | yes | `none`, `basic`, or `oauth2` |
| `basicAuth.username` | if `authMethod: basic` | HTTP Basic username |
| `basicAuth.password` | if `authMethod: basic` | HTTP Basic password |
| `oauth2.tokenUrl` | if `authMethod: oauth2` | Token endpoint URL |
| `oauth2.clientId` | if `authMethod: oauth2` | OAuth2 client ID |
| `oauth2.clientSecret` | if `authMethod: oauth2` | OAuth2 client secret |
| `oauth2.scope` | no | Space-separated scopes added to the token request |
| `oauth2.authMethod` | no | How to send credentials to the token endpoint: `body` (default) or `basic` |
| `oauth2.extraParams` | no | Additional key/value pairs added to the token request body (e.g. `audience`) |
| `ehrIdSystem` | no | Identifier system of this CDR's EHR IDs in a central PIX manager; default `<baseUrl>/openehr/ehr-id` (see [Patient identity](#patient-identity-interceptorpix)) |

The CDR to use on a given request is selected via the `X-OpenEhrCdr` request header, matched
against the `id` field.

| Scenario | Behaviour |
|---|---|
| Header present, known `id` | routes to that CDR |
| Header present, unknown `id` | falls back to first CDR (warns) |
| Header absent | falls back to first CDR (warns) |
| Header value is `fhir` | passes through to Firely (create flow only) |
| Comma-separated values (e.g. `local,cloud`) | provisions EHR in all listed CDRs (Patient create only) |

### openFHIR service (`OpenFhir.BaseUrl`)

The configured openFHIR instance must be **version 3.0.0 or newer** — the plugin calls the
`POST /$tofhir` and `POST /$toopenehr` FHIR operations (plus the legacy `/openfhir/toaql`).

```json
{
  "OpenFhirPlugin": {
    "OpenFhir": {
      "BaseUrl": "https://sandbox.open-fhir.com",
      "OAuth2": {
        "TokenUrl": "https://sandbox.open-fhir.com/auth/realms/open-fhir/protocol/openid-connect/token",
        "ClientId": "my-client",
        "ClientSecret": "my-secret",
        "Scope": ""
      }
    }
  }
}
```

### Patient identity (`Interceptor.Pix`)

A patient has a different EHR ID in each CDR. `Interceptor.Pix.Mode` sets where the plugin looks them up:

| Mode | EHR IDs are looked up in |
|---|---|
| `local` (default) | the Patient resource in this Firely Server, which has an identifier per CDR |
| `pixm` | a central patient identifier manager that supports IHE [PIXm](https://profiles.ihe.net/ITI/PIXm/) |

Use `pixm` when something other than this Firely Server also has to find a patient's EHRs, such as an openEHR
federation gateway or a second FHIR server that writes to the same CDR. The Patient resource still gets a copy of each
EHR ID, but the PIX manager's answer wins.

```json
{
  "OpenFhirPlugin": {
    "Interceptor": {
      "Pix": {
        "Mode": "pixm",
        "BaseUrl": "http://pix-manager:8080/fhir",
        "PatientIdSystem": "http://firely:4080/Patient",
        "ReportedIdentifierSystems": [ "http://fhir.nl/fhir/NamingSystem/bsn" ]
      }
    }
  }
}
```

| Property | Required for `pixm` | Description |
|---|---|---|
| `BaseUrl` | yes | FHIR base URL of the PIX manager |
| `PatientIdSystem` | yes | Identifier system under which the PIX manager knows this server's Patient ids. Each FHIR server needs its own |
| `ReportedIdentifierSystems` | no | Systems of the Patient identifiers to report with an EHR ID, such as a national patient number |
| `Timeout` | no | Time to wait for each answer, as `hh:mm:ss`; default `00:00:05` |
| `OAuth2.*` | no | Client credentials for the PIX manager, with the same keys as `OpenFhir.OAuth2` |

Firely Server doesn't start in `pixm` mode without the required settings.

What the plugin sends, always as FHIR R4:

| When | Request |
|---|---|
| an EHR ID is needed | `GET /Patient/$ihe-pix?sourceIdentifier=<system>\|<value>&targetSystem=<ehrIdSystem>` (ITI-83), first with the Patient id, then with each reported identifier |
| an EHR was created or linked, or the Patient was updated | `PUT /Patient?identifier=<ehrIdSystem>\|<EHR ID>` (ITI-104), one per CDR, with only the identifiers: EHR ID, Patient id and the reported ones |
| a Patient with EHRs in more than one CDR was updated | first `GET /Patient/$ihe-pix?sourceIdentifier=<ehrIdSystem>\|<EHR ID>&targetSystem=<system>` (ITI-83) for each EHR, with `PatientIdSystem` and each of `ReportedIdentifierSystems`, to be able to restore what the PIX manager had |

- **The PIX manager must know the identifier systems**: `PatientIdSystem`, the reported ones, and the `ehrIdSystem` of
  every CDR.
- **The PIX manager must keep every Patient id reported for an EHR.** A person registered twice, or in two FHIR servers,
  is reported once per registration. If the last report replaces the others, those registrations find their EHR only by
  the reported identifiers, and lose it when one of these is corrected.
- **The PIX manager must refuse a second EHR for one person in one CDR.** The plugin can't prevent it when two servers
  register the same person at the same moment.
- **No EHR is created unless the PIX manager says that there is none**: a `200` without a `targetIdentifier` in the
  CDR's `ehrIdSystem`, or a `404` with an `OperationOutcome` of code `not-found`. On any other answer, or none, the
  request fails. While the PIX manager is down, patients can't be created and openEHR data can't be stored or queried.
- **A person registered twice keeps one EHR per CDR**, if both registrations have the same reported identifier.
- **A Patient update is saved before it is reported.** If the report fails, the client gets a `500` and has to repeat the
  update. In a batch, that entry has the `500`. A transaction fails as a whole. If a transaction fails after a Patient in
  it was reported, the PIX manager keeps the reported identifiers until the next update of that Patient.
- **A corrected identifier is reported for all of a Patient's EHRs or for none.** If the Patient has EHRs in more than
  one CDR and one of the reports fails, the old identifiers are reported again. Only if that fails too, for example
  because the PIX manager went down in between, can the PIX manager be left with both. The log names the patient and the
  CDR; correct that record there.
- **A correction that could not be reported is made up for** when the update is repeated, or when data is first stored
  for the Patient in another CDR. Until then, the PIX manager has the old identifiers.
- **A failed report can leave an unused EHR**: if the PIX manager goes down between the lookup and the report of a new
  Patient, the Patient is deleted again, but its EHR stays in the CDR.
- **Patients created with `PUT` or in a bundle** get their EHR when openEHR data is first stored for them, in both modes.
  So do those created with a `POST` that isn't answered with the Patient as JSON (`Accept` with XML, or `Prefer` with
  `return=minimal` or `return=OperationOutcome`).
- **A copied Patient doesn't get the EHR of the original.** On `POST`, all EHR IDs that came with the Patient are
  removed. For a copy created in one of the ways in the previous point, storing openEHR data fails until the copied EHR
  ID is removed from it. The plugin can't tell if the original was never reported, because it is from before the switch.
  In `local` mode there is no such protection: remove the EHR IDs when copying a Patient.
- **The PIX manager must answer an unknown EHR ID with that `404`** when it is the `sourceIdentifier`. The plugin takes a
  `200` to mean that the EHR was already reported for someone.
- **Patients from before the switch** are reported with their existing EHR the next time data is stored for them. Until
  then, queries for them find no EHR.
- **Identifiers stay out of the log**: the plugin doesn't log or trace the addresses of its calls to the PIX manager.

---

## Technical Details

### FhirCreateMiddleware

An ASP.NET Core middleware that sits in front of Firely Server and intercepts inbound `POST` requests,
routing them to an openEHR CDR instead of letting Firely store them, when a configured profile matches.

#### When it triggers

A request is intercepted when **all** of the following are true:

1. The HTTP method is `POST`
2. The `X-OpenEhrCdr` request header is not `fhir` (requests explicitly targeting Firely pass through; without the
   header, the first CDR in the registry is used)
3. The parsed FHIR resource has at least one entry in `meta.profile` that matches a URL in
   `InterceptedProfiles`

Profile matching checks the resource itself first. For `Bundle` resources, if the bundle's own meta does not match, each
entry resource is also checked in order.

#### Flow

```
POST /fhir
    │
    ├─ not POST?                         → pass through to Firely
    ├─ X-OpenEhrCdr header is "fhir"?    → pass through to Firely
    ├─ body not parseable as FHIR?       → pass through to Firely
    ├─ no configured profile matched?    → pass through to Firely (logged at INFO)
    │
    └─ profile matched (logged at INFO)
           │
           ├─ resolve patient ID from resource
           │     ├─ Bundle → recurse into each entry resource
           │     └─ any resource type → try per-type FHIRPath expressions in order
           │           (e.g. Observation: subject → performer)
           │           filters to references of type Patient, returns first non-blank ID part
           ├─ look up EHR ID (Interceptor.Pix)
           │     ├─ local → on the Patient in Firely
           │     ├─ pixm  → in the PIX manager (no clear answer → error, no EHR is created)
           │     └─ if not found → provision new EHR on CDR, save its ID on the Patient,
           │                       and in pixm mode report it to the PIX manager (an EHR ID that is
           │                       on the Patient but was never reported is used instead of a new EHR)
           ├─ convert resource to openEHR format via openFHIR POST /$toopenehr?format=canonical
           │     (FHIR Bundle sent directly as the body; the composition JSON comes back in
           │      Parameters.parameter[name=composition].valueString; engine warnings in the
           │      optional outcome parameter are logged)
           ├─ store on CDR
           └─ return HTTP 201 + Location header  (Firely never sees the request)
```

#### Configuration

```json
{
  "OpenFhirPlugin": {
    "Interceptor": {
       // Profiles that trigger the OpenEHR store flow (FhirCreateMiddleware).
       // Any POST whose resource meta.profile matches one of these URLs is forwarded to the CDR.
      "FhirCreateFilter": {
        "InterceptedProfiles": [
          "http://hl7.org/fhir/uv/ips/StructureDefinition/Composition-uv-ips"
        ]
      }
    }
  }
}
```

#### Patient reference resolution

The middleware must extract a patient ID from the resource in order to look up or provision an EHR.
For `Bundle` resources it recurses into each entry. For all other resource types it tries a set of
FHIRPath expressions in priority order, keeping the first reference whose resource type is `Patient`
(or is untyped).

---

### FhirQueryMiddleware

An ASP.NET Core middleware that intercepts FHIR search `GET` requests and routes them to openEHR instead of Firely.

#### When it triggers

A request is intercepted when **all** of the following are true:

1. The HTTP method is `GET`
2. A `patient` query parameter is present (used to resolve the EHR ID)
3. At least one configured rule matches the request (see Configuration below)

If no rule matches, the request passes through to Firely (logged at INFO).

#### Flow

```
GET /fhir/AllergyIntolerance?patient=123
    │
    ├─ not GET?              → pass through to Firely
    ├─ no patient param?     → pass through to Firely
    ├─ no rule matched?      → pass through to Firely (logged at INFO)
    │
    └─ rule matched
           │
           ├─ resolve EHR ID (Interceptor.Pix): on the Patient (local) or in the PIX manager (pixm)
           │     └─ if not found → error (no provisioning for query path)
           ├─ build fhirPath (/ResourceType?remaining-params, patient excluded)
           ├─ call openFHIR /openfhir/toaql
           ├─ execute returned AQLs against CDR
           ├─ call openFHIR POST /$tofhir with AQL result rows
           │     (Parameters body: composition = stringified rows, templateId, context with
           │      ehr_id + patient reference; engine-marked Provenance and OperationOutcome
           │      entries are stripped from the returned Bundle — Provenance produced by a
           │      mapping itself is kept)
           ├─ filter result bundle to requested resource type
           ├─ set Patient/{id} reference on each returned resource
           └─ return HTTP 200 searchset Bundle  (Firely never sees the request)
```

#### Configuration

Rules are evaluated in order; the first match wins. Each rule has a `FhirQuery` map of key/value pairs that must **all** be present on the incoming request.

The special key `_resourceType` matches against the last path segment of the URI (e.g. `AllergyIntolerance`) rather than a query parameter. Use `*` as a value to match any non-absent value.

```json
{
  "OpenFhirPlugin": {
    "Interceptor": {
       // Rules that trigger the OpenEHR query flow (FhirQueryMiddleware).
       // If none of the rules match, query happens against the FHIR server directly
       // This section has nothing to do with the IPS ($summary)
       // Use _resourceType to match the last path segment of the URI.
       // Use * as a value to match any non-absent value.
      "FhirQueryFilter": {
        "Rules": [
          { "FhirQuery": { "_resourceType": "AllergyIntolerance" } },
          { "FhirQuery": { "_resourceType": "Condition" } },
          { "FhirQuery": { "_resourceType": "Observation", "category": "laboratory" } }
        ]
      }
    }
  }
}
```

Rules are evaluated in order and the first match wins, so put more specific rules (more criteria) before broader ones.

##### Wildcard value `*`

Setting a criterion value to `*` means the key must be present but any value is accepted. For `_resourceType`, `*` matches any resource type present in the URI.

```json
[
  { "FhirQuery": { "_resourceType": "Observation", "category": "*" } },
  { "FhirQuery": { "_resourceType": "*", "status": "final" } }
]
```

| Request URL                                            | `_resourceType=Observation, category=*` | `_resourceType=*, status=final` |
|--------------------------------------------------------|-----------------------------------------|---------------------------------|
| `GET /fhir/Observation?patient=1&category=laboratory`  | yes                                     | no — no `status` param          |
| `GET /fhir/Observation?patient=1&category=vital-signs` | yes                                     | no — no `status` param          |
| `GET /fhir/Observation?patient=1`                      | no — `category` absent                  | no — no `status` param          |
| `GET /fhir/Condition?patient=1&status=final`           | no — wrong resource type                | yes                             |
| `GET /fhir/Observation?patient=1&status=final`         | no — `category` absent                  | yes                             |

---

### IpsSummaryService (`$summary`)

Handles `GET /fhir/Patient/{id}/$summary` and returns an [IPS](https://hl7.org/fhir/uv/ips/) document `Bundle` assembled from the patient's openEHR CDR data.

#### Flow

```
GET /fhir/Patient/123/$summary
    │
    ├─ resolve EHR ID (Interceptor.Pix): on the Patient (local) or in the PIX manager (pixm)
    │     └─ if not found → HTTP 404 (no provisioning for the summary)
    │
    └─ for each IPS section (AllergyIntolerance, Condition, MedicationStatement, ...)
          ├─ call openFHIR /openfhir/toaql with Ips.TemplateId
          └─ execute returned AQLs against CDR → collect rows
    │
    ├─ call openFHIR POST /$tofhir with all collected rows + Ips.TemplateId
    │     (context carries ehr_id + patient reference; engine-marked Provenance and
    │      OperationOutcome entries are stripped from the returned Bundle)
    ├─ inject Patient resource and update subject references
    └─ return HTTP 200 IPS document Bundle
```

#### Configuration

```json
{
  "OpenFhirPlugin": {
    "Interceptor": {
      "Ips": {
        "TemplateId": "International Patient Summary"
      }
    }
  }
}
```

| Property | Default | Description |
|---|---|---|
| `TemplateId` | `"International Patient Summary"` | openEHR template ID passed to openFHIR for all IPS section queries |
