"""A minimal in-memory IHE PIXm manager for the integration tests.

  PUT /fhir/Patient?identifier=<system>|<value>                            ITI-104 feed
  GET /fhir/Patient/$ihe-pix?sourceIdentifier=<s>|<v>&targetSystem=<uri>   ITI-83 query
  GET /records                                                             what was fed, for assertions

Records that share an identifier in a trusted domain (any domain that does not end in ehr-id) belong to one
person, and links are followed from there. Records with different person numbers are never one person: the
query answers 409 when the source identifier is in two such records.
"""
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

records = {}  # feed key -> set of "system|value"


def person(record):
    """Every identifier of the person that this record is about."""
    found = set(record)
    while True:
        trusted = {t for t in found if not t.split("|")[0].endswith("ehr-id")}
        linked = found.union(*(ids for ids in records.values() if ids & trusted))
        if linked == found:
            break
        found = linked
    numbers = {t for t in found if t.split("|")[0].endswith("/person-number")}
    return frozenset(record if len(numbers) > 1 else found)


def persons(token):
    """The persons that token may belong to. More than one if their records contradict each other."""
    return {person(ids) for ids in records.values() if token in ids}


class Handler(BaseHTTPRequestHandler):
    def answer(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/fhir+json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def outcome(self, status, code):
        self.answer(status, {"resourceType": "OperationOutcome", "issue": [{"severity": "error", "code": code}]})

    def do_PUT(self):
        url = urlsplit(self.path)
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if url.path != "/fhir/Patient":
            return self.outcome(404, "processing")
        key = parse_qs(url.query)["identifier"][0]
        status = 200 if key in records else 201
        records[key] = {f'{i["system"]}|{i["value"]}' for i in body["identifier"]}
        self.answer(status, body)

    def do_GET(self):
        url = urlsplit(self.path)
        if url.path == "/records":
            return self.answer(200, {k: sorted(v) for k, v in records.items()})
        if url.path != "/fhir/Patient/$ihe-pix":
            return self.outcome(404, "processing")
        query = parse_qs(url.query)
        found = persons(query["sourceIdentifier"][0])
        if not found:
            return self.outcome(404, "not-found")
        if len(found) > 1:
            return self.outcome(409, "multiple-matches")
        known = found.pop()
        target = query["targetSystem"][0]
        self.answer(200, {"resourceType": "Parameters", "parameter": [
            {"name": "targetIdentifier", "valueIdentifier": {"system": target, "value": t.split("|", 1)[1]}}
            for t in sorted(known) if t.split("|")[0] == target]})


ThreadingHTTPServer(("", 8080), Handler).serve_forever()
