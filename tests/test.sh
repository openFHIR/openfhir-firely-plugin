#!/bin/bash
set -e

# ── Colours ──────────────────────────────────────────────────────────────────
# tput fails on non-TTY/dumb terminals (e.g. CI runners) and would trip set -e.
if [ -t 1 ] && command -v tput >/dev/null && [ "${TERM:-dumb}" != "dumb" ]; then
    RESET=$(tput sgr0)
    BOLD=$(tput bold)
    GREEN=$(tput setaf 2)
    CYAN=$(tput setaf 6)
    YELLOW=$(tput setaf 3)
    RED=$(tput setaf 1)
else
    RESET=""; BOLD=""; GREEN=""; CYAN=""; YELLOW=""; RED=""
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
COLLECTION="$SCRIPT_DIR/openFHIR Firely Plugin Tests.postman_collection.json"

# ── Helpers ───────────────────────────────────────────────────────────────────
log()  { echo -e "${CYAN}${BOLD}[test.sh]${RESET} $*"; }
ok()   { echo -e "${GREEN}${BOLD}[test.sh] ✓ $*${RESET}"; }
warn() { echo -e "${YELLOW}${BOLD}[test.sh] ⚠ $*${RESET}"; }
fail() { echo -e "${RED}${BOLD}[test.sh] ✗ $*${RESET}"; exit 1; }

wait_for_http() {
    local url=$1
    local label=${2:-"$url"}
    local timeout=${3:-120}
    local container=${4:-}
    log "Waiting for $label to be ready..."
    local elapsed=0
    until curl -sf "$url" > /dev/null 2>&1; do
        # Don't poll a dead container for the rest of the timeout.
        if [ -n "$container" ] && [ "$(docker inspect -f '{{.State.Running}}' "$container" 2>/dev/null)" != "true" ]; then
            fail "Container '$container' exited while waiting for $label — check its logs"
        fi
        sleep 2
        elapsed=$((elapsed + 2))
        if [ $elapsed -ge $timeout ]; then
            fail "Timed out waiting for $label after ${timeout}s"
        fi
    done
    ok "$label is ready"
}

wait_for_http_not_status() {
    local url=$1
    local bad_status=$2
    local label=${3:-"$url"}
    local timeout=${4:-180}
    log "Waiting for $label to leave HTTP $bad_status..."
    local elapsed=0
    until [ "$(curl -s -o /dev/null -w '%{http_code}' "$url")" != "$bad_status" ]; do
        sleep 2
        elapsed=$((elapsed + 2))
        if [ $elapsed -ge $timeout ]; then
            fail "Timed out waiting for $label to leave HTTP $bad_status after ${timeout}s"
        fi
    done
    ok "$label is ready"
}

wait_for_log() {
    local container=$1
    local pattern=$2
    local timeout=${3:-120}
    log "Waiting for container '$container' to log: $pattern"
    local elapsed=0
    until docker logs "$container" 2>&1 | grep -q "$pattern"; do
        sleep 2
        elapsed=$((elapsed + 2))
        if [ $elapsed -ge $timeout ]; then
            fail "Timed out waiting for '$container' log pattern after ${timeout}s"
        fi
    done
    ok "Container '$container' is ready"
}

cleanup() {
    local status=$?
    cd "$SCRIPT_DIR"
    # On CI, capture container logs before teardown removes them: full logs
    # to docker-logs.txt (uploaded as a workflow artifact), a bounded tail
    # per service to the workflow log.
    if [ "$status" -ne 0 ] && [ "${GITHUB_ACTIONS:-}" = "true" ]; then
        warn "Run failed (exit $status) — dumping container logs before teardown"
        docker compose logs --no-color > "$SCRIPT_DIR/docker-logs.txt" 2>&1 || true
        for svc in firely pix-manager openfhir mongodb ehrbase ehrbase-postgres; do
            echo "::group::docker compose logs: $svc (last 400 lines)"
            docker compose logs --no-color --tail=400 "$svc" 2>&1 || true
            echo "::endgroup::"
        done
    fi
    log "Tearing down containers..."
    docker compose down 2>/dev/null || true
}

# ── Preflight checks ──────────────────────────────────────────────────────────
command -v docker   > /dev/null || fail "'docker' not found in PATH"
command -v newman   > /dev/null || fail "'newman' not found — install with: npm install -g newman"
command -v dotnet   > /dev/null || fail "'dotnet' not found in PATH"
command -v python3  > /dev/null || fail "'python3' not found in PATH"

if [ ! -f "$SCRIPT_DIR/licenses/firely-license.json" ]; then
    fail "Missing $SCRIPT_DIR/licenses/firely-license.json — copy your Firely license here before running tests"
fi
if [ ! -f "$SCRIPT_DIR/licenses/openfhir-license.json" ]; then
    fail "Missing $SCRIPT_DIR/licenses/openfhir-license.json — copy your openFHIR license here before running tests"
fi

# ── Step 1: Build the plugin ──────────────────────────────────────────────────
log "Building OpenFhirFirelyPlugin..."
dotnet build "$REPO_ROOT/src/OpenFhirFirelyPlugin/OpenFhirFirelyPlugin.csproj" \
    --configuration Release \
    --nologo \
    -v quiet
ok "Plugin built → $REPO_ROOT/plugins/"

# ── Step 2: Bring up docker-compose ──────────────────────────────────────────
cd "$SCRIPT_DIR"

# Ensure any previous run is cleaned up
docker compose down --remove-orphans 2>/dev/null || true

log "Starting containers..."
docker compose up -d

# Register cleanup on exit (success or failure)
trap cleanup EXIT

# ── Step 3: Wait for all services ────────────────────────────────────────────
wait_for_log  "mongodb-test"       "Waiting for connections"          60
wait_for_log  "ehrbase-postgres-test" "database system is ready"      60
wait_for_http "http://localhost:8081/ehrbase/rest/openehr/v1/definition/template/adl1.4" \
              "EHRbase"            180  ehrbase-test
wait_for_http "http://localhost:8080/health" \
              "openFHIR"          180  openfhir-test
wait_for_http "http://localhost:4080/metadata" \
              "Firely" 1800 firely-test

# ── Step 4: Run Newman ────────────────────────────────────────────────────────
log "Running Postman collection with Newman..."
newman run "$COLLECTION" \
    --reporters cli,junit \
    --reporter-junit-export "$SCRIPT_DIR/newman-report.xml" \
    --bail

ok "All Newman tests passed!"

# ── Step 5: Patient identity ──────────────────────────────────────────────────
PERSON_SYSTEM="http://example.org/person-number"
EHR_ID_SYSTEM="http://openehr.org/NamingSystem/ehr-id"
R4="application/fhir+json; fhirVersion=4.0"
STU3="application/fhir+json; fhirVersion=3.0"

# request <method> <path> <body> [fhir media type] [extra curl args] → BODY, STATUS and curl's exit code in CURL
request() {
    local method=$1 path=$2 body=$3 type=${4:-$R4}
    shift $(( $# < 4 ? $# : 4 ))
    BODY=$(curl -s -w '\n%{http_code}' -X "$method" -H "Content-Type: $type" -H "Accept: $type" "$@" \
        -d "$body" "http://localhost:4080$path") && CURL=0 || CURL=$?
    STATUS=${BODY##*$'\n'}
    BODY=${BODY%$'\n'*}
}
# json <python expression over the parsed input d>
json() { python3 -c "import json, sys; d = json.load(sys.stdin); print($1)"; }
# patient <person number> [id] → a Patient resource
patient() {
    echo "{\"resourceType\":\"Patient\"${2:+,\"id\":\"$2\"},\"identifier\":[{\"system\":\"$PERSON_SYSTEM\",\"value\":\"$1\"}]}"
}
# create_patient <person number> [fhir media type] [extra curl args] → PATIENT_ID and EHR_IDS (cdr:ehr id, ...)
create_patient() {
    local number=$1 type=${2:-$R4}
    shift $(( $# < 2 ? $# : 2 ))
    request POST /Patient "$(patient "$number")" "$type" "$@"
    [ "$STATUS" = 201 ] || fail "Patient create answered $STATUS: $BODY"
    PATIENT_ID=$(json 'd["id"]' <<< "$BODY")
    EHR_IDS=$(json "' '.join(i['assigner']['display'] + ':' + i['value'] for i in d['identifier'] if i['system'] == '$EHR_ID_SYSTEM')" <<< "$BODY")
}
ehr_count() {
    docker exec ehrbase-postgres-test psql -U postgres -d ehrbase -Atc 'select count(*) from ehr.ehr'
}
# reported <person number> → the EHR IDs of CDR 'local' that the PIX manager knows for that person
reported() {
    curl -s http://localhost:4081/records | json "' '.join(t.split('|')[1] for r in d.values() \
        if '$PERSON_SYSTEM|$1' in r for t in r if t.startswith('http://ehrbase:8080/ehrbase/rest/openehr/ehr-id|'))"
}

BEFORE=$(ehr_count)
create_patient 990000001 "$R4" -H 'X-OpenEhrCdr: local,cloud'
[[ "$EHR_IDS" =~ ^local:[^\ ]+\ cloud:[^\ ]+$ ]] || fail "the response doesn't have the EHR IDs of both CDRs: $EHR_IDS"
[ "$(ehr_count)" = $((BEFORE + 2)) ] || fail "expected one new EHR per CDR"
create_patient 990000002 "$R4" -H 'X-OpenEhrCdr: local,local'
[ "$(ehr_count)" = $((BEFORE + 3)) ] || fail "naming a CDR twice created two EHRs"
ok "local: one EHR per CDR, all of them in the response"

log "Restarting Firely with a central PIX manager..."
PIX_MODE=pixm docker compose up -d firely
wait_for_http "http://localhost:4080/metadata" "Firely (pixm)" 300 firely-test

for type in "$R4" "$STU3"; do
    number=99000010${type: -3:1}
    create_patient "$number" "$type"
    EHR_ID=${EHR_IDS#local:}
    [ -n "$EHR_ID" ] || fail "pixm: patient has no EHR identifier: $BODY"
    [ "$(reported "$number")" = "$EHR_ID" ] || fail "pixm: the PIX manager does not know the new EHR ($type)"
done
ok "pixm: new EHRs reported to the PIX manager (R4 and STU3)"

create_patient 990000201
FIRST_EHR_IDS=$EHR_IDS
create_patient 990000201
[ "$EHR_IDS" = "$FIRST_EHR_IDS" ] || fail "pixm: a person registered twice got a second EHR"
ok "pixm: a person registered twice keeps one EHR"

STALE="{\"system\":\"$EHR_ID_SYSTEM\",\"value\":\"stale\",\"assigner\":{\"display\":\"local\"}}"
request POST /Patient "$(patient 990000201 | sed "s|\]}$|,$STALE]}|")"
STORED=$(curl -s -H "Accept: $R4" "http://localhost:4080/Patient/$(json 'd["id"]' <<< "$BODY")")
for answer in "$BODY" "$STORED"; do
    [ "$(json "[i['value'] for i in d['identifier']]" <<< "$answer")" = "['990000201', '${FIRST_EHR_IDS#local:}']" ] \
        || fail "pixm: the EHR ID of the PIX manager did not replace the one on the patient: $answer"
done
ok "pixm: the PIX manager's EHR ID wins over the one on the patient"

COPIED=${STALE/stale/${FIRST_EHR_IDS#local:}}
request POST /Patient "$(patient 990000202 | sed "s|\]}$|,$COPIED,${COPIED/local/cloud}]}|")"
[ "$STATUS" = 201 ] || fail "pixm: patient create answered $STATUS: $BODY"
STORED=$(curl -s -H "Accept: $R4" "http://localhost:4080/Patient/$(json 'd["id"]' <<< "$BODY")")
for answer in "$BODY" "$STORED"; do
    [ "$(json "[i.get('assigner', {}).get('display') for i in d['identifier']]" <<< "$answer")" = "[None, 'local']" ] \
        || fail "pixm: a copied patient kept an EHR ID of the original: $answer"
    [[ "$answer" != *"${FIRST_EHR_IDS#local:}"* ]] || fail "pixm: a copied patient got the EHR of the original: $answer"
done
ok "pixm: a patient copied from another one gets its own EHR"

create_patient 990000600 "$R4" -H 'X-OpenEhrCdr: local,cloud'
request PUT "/Patient/$PATIENT_ID" "$(patient 990000601 "$PATIENT_ID")"
[ "$STATUS" = 200 ] || fail "pixm: correcting the person number of a patient with two EHRs answered $STATUS: $BODY"
# known <person number> → the EHRs that the PIX manager has under that number, as cdr:ehr id
known() {
    curl -s http://localhost:4081/records | json "' '.join(sorted(k.replace('http://ehrbase:8080/ehrbase/rest/openehr/ehr-id|', 'local:')\
        .replace('urn:test:cloud:ehr-id|', 'cloud:') for k, r in d.items() if '$PERSON_SYSTEM|$1' in r))"
}
[ "$(known 990000601)" = "${EHR_IDS#* } ${EHR_IDS% *}" ] || fail "pixm: not every EHR has the corrected number: $(known 990000601)"
[ -z "$(known 990000600)" ] || fail "pixm: the PIX manager still has the old person number: $(known 990000600)"
ok "pixm: a corrected person number replaces the old one for the EHRs in both CDRs"

create_patient 990000300
EHR_ID=${EHR_IDS#local:}
# expect_reported <how> <person number>
expect_reported() {
    [ "$STATUS" = 200 ] || fail "pixm: update by $1 answered $STATUS: $BODY"
    [ "$(reported "$2")" = "$EHR_ID" ] || fail "pixm: person number corrected by $1 was not reported: $BODY"
}
request PUT "/Patient/$PATIENT_ID" "$(patient 990000301 "$PATIENT_ID")"
expect_reported PUT 990000301
request PATCH "/Patient/$PATIENT_ID" '{"resourceType":"Parameters","parameter":[{"name":"operation","part":[
    {"name":"type","valueCode":"replace"},
    {"name":"path","valueString":"Patient.identifier[0].value"},
    {"name":"value","valueString":"990000302"}]}]}'
expect_reported PATCH 990000302
request PUT "/Patient?identifier=$PERSON_SYSTEM%7C990000302" "$(patient 990000303)"
expect_reported "conditional PUT" 990000303
number=990000304
for bundle in batch transaction; do
    request POST / "{\"resourceType\":\"Bundle\",\"type\":\"$bundle\",\"entry\":[{
        \"fullUrl\":\"http://localhost:4080/Patient/$PATIENT_ID\",\"resource\":$(patient $number "$PATIENT_ID"),
        \"request\":{\"method\":\"PUT\",\"url\":\"Patient/$PATIENT_ID\"}}]}"
    expect_reported "$bundle" $number
    number=$((number + 1))
done
ok "pixm: corrected person numbers reported (PUT, PATCH, conditional PUT, batch and transaction)"

# store_allergy <patient id> → stores openEHR data for the patient
store_allergy() {
    request POST / "{\"resourceType\":\"Bundle\",\"type\":\"transaction\",\"entry\":[{\"resource\":{
        \"resourceType\":\"AllergyIntolerance\",
        \"meta\":{\"profile\":[\"http://nictiz.nl/fhir/StructureDefinition/zib-AllergyIntolerance\"]},
        \"code\":{\"coding\":[{\"system\":\"http://snomed.info/sct\",\"code\":\"288328004\",\"display\":\"Bee venom\"}]},
        \"patient\":{\"reference\":\"Patient/$1\"}}}]}"
}
BEFORE=$(ehr_count)
ID=pixm-$(date +%s)
request PUT "/Patient/$ID-new" "$(patient 990000500 "$ID-new")"
[ "$STATUS" = 201 ] || fail "pixm: patient create by PUT answered $STATUS: $BODY"
store_allergy "$ID-new"
[ "$STATUS" = 201 ] || fail "pixm: storing data for a patient without an EHR answered $STATUS: $BODY"
[ "$(ehr_count)" = $((BEFORE + 1)) ] || fail "pixm: storing data did not create one EHR"
STORED_IN=$(reported 990000500)
[ -n "$STORED_IN" ] || fail "pixm: the EHR created for the data was not reported"
request PUT "/Patient/$ID-copy" "$(patient 990000501 "$ID-copy" | sed "s|\]}$|,${STALE/stale/$STORED_IN}]}|")"
[ "$STATUS" = 201 ] || fail "pixm: patient create by PUT answered $STATUS: $BODY"
store_allergy "$ID-copy"
[[ "$STATUS" = 500 && "$BODY" == *"not linked to this patient"* ]] \
    || fail "pixm: storing data for a copied patient was not refused ($STATUS): $BODY"
[ -z "$(reported 990000501)" ] || fail "pixm: a copied patient was linked to the EHR of the original"
ok "pixm: stored data gets a reported EHR, and never the one of a copied patient"

BEFORE=$(ehr_count)
docker compose pause pix-manager
request PUT "/Patient/$PATIENT_ID" "$(patient 990000306 "$PATIENT_ID")"
[ "$STATUS" = 500 ] || fail "pixm: patient update with the PIX manager down answered $STATUS, expected 500"
HEADERS=$(mktemp)
request POST /Patient "$(patient 990000400)" "$R4" -D "$HEADERS"
[ "$STATUS" = 500 ] || fail "pixm: patient create with the PIX manager down answered $STATUS, expected 500"
[ "$CURL" = 0 ] || fail "pixm: the answer to the failed create was cut off (curl exit $CURL): $BODY"
json 'd["issue"]' <<< "$BODY" > /dev/null || fail "pixm: the answer to the failed create is not an OperationOutcome"
! grep -i '^location:' "$HEADERS" || fail "pixm: the answer to the failed create points at the deleted patient"
rm -f "$HEADERS"
docker compose unpause pix-manager
[ "$(ehr_count)" = "$BEFORE" ] || fail "pixm: an EHR was created with the PIX manager down"
FOUND=$(curl -s -G -H "Accept: $R4" http://localhost:4080/Patient \
    --data-urlencode "identifier=$PERSON_SYSTEM|990000400" | json 'len(d.get("entry", []))')
[ "$FOUND" = 0 ] || fail "pixm: the patient still exists after its creation failed"
ok "pixm: no patient or EHR is created while the PIX manager is down"

request PUT "/Patient/$PATIENT_ID" "$(patient 990000306 "$PATIENT_ID")"
expect_reported "a repeated PUT" 990000306
ok "pixm: repeating a failed update reports it"

if docker logs firely-test 2>&1 | grep -vE 'Request (starting|finished) ' | grep -q 99000; then
    fail "pixm: a person number ended up in Firely's log"
fi
ok "pixm: no person numbers in the log"

# ── Summary ───────────────────────────────────────────────────────────────────
echo ""
echo -e "${GREEN}${BOLD}=========================================================${RESET}"
echo -e "${GREEN}${BOLD}         Integration Tests: All Passed!                  ${RESET}"
echo -e "${GREEN}${BOLD}=========================================================${RESET}"
echo -e "${CYAN}  Collection: openFHIR Firely Plugin Tests${RESET}"
echo -e "${CYAN}  Covers:${RESET}"
echo -e "${CYAN}    • openFHIR state preparation (OPTs, models, contexts)${RESET}"
echo -e "${CYAN}    • Patient create R4 + STU3 → EHR provisioned in EHRbase${RESET}"
echo -e "${CYAN}    • EHR identifier present in 201 response and on re-read${RESET}"
echo -e "${CYAN}    • AllergyIntolerance STU3+R4 → stored as openEHR composition${RESET}"
echo -e "${CYAN}    • FHIR query ← openEHR (AllergyIntolerance search)${RESET}"
echo -e "${CYAN}    • \$summary operation → IPS Bundle with Composition + AI${RESET}"
echo -e "${CYAN}    • One EHR per CDR when a patient is created in several${RESET}"
echo -e "${CYAN}    • Central PIX manager: EHRs and corrected identifiers reported, none created while it is down${RESET}"
echo -e "${GREEN}${BOLD}=========================================================${RESET}"
