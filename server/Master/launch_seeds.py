import argparse
import json
import sys
import urllib.parse
import urllib.request
from pathlib import Path

STAGE_COMBINATIONS = 16

CHAMAELEO = "chamaeleo-and-dt4dds"
DNA_AEON = "dna-aeon-and-dt4dds"

ERROR_CORRECTIONS = {
    "no error correction": None,
    "Hamming": {"name": "Hamming", "params": {}},
    "ReedSolomon": {"name": "ReedSolomon", "params": {"check_size": 3}},
}

#DILUTIONS = [0.00002, 0.00003, 0.00004, 0.0001, 0.001]
DILUTIONS = [0.005]

#DNA_AEON_DILUTIONS = [0.000004, 0.000008, 0.000013, 0.00002]
DNA_AEON_DILUTIONS = [0.000003]

SCHEMES = ["Church", "YinYangCode"]

CODECS = [
    {
        "name": f"Chamaeleo {scheme} + {correction}",
        "pipeline": CHAMAELEO,
        "encode": {"scheme": scheme, "params": {}, "error_correction": ERROR_CORRECTIONS[correction],
                   "segment_length": 120, "index_length": 16},
        "dilutions": DILUTIONS,
    }
    for scheme in SCHEMES
    for correction in ERROR_CORRECTIONS
] + [
    {
        "name": "DNA-Aeon",
        "pipeline": DNA_AEON,
        "encode": None,
        "dilutions": DNA_AEON_DILUTIONS,
    }
]

SEEDS = range(1, 11)


def plan(pipeline, from_seed):
    for seed in SEEDS:
        if seed < from_seed:
            continue
        for codec in CODECS:
            if codec["pipeline"] != pipeline:
                continue
            params = {"seed_dt4dds": seed}
            if codec["encode"] is not None:
                params["encode"] = codec["encode"]
            params["dilution_values"] = codec["dilutions"]
            yield codec, seed, {"pipelineType": codec["pipeline"], "email": None, "params": params}


def send(method, url, body, content_type):
    request = urllib.request.Request(url, data=body, method=method, headers={"Content-Type": content_type,
                                                                              "Accept": "application/json"})
    try:
        with urllib.request.urlopen(request) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as e:
        sys.exit(f"{method} {url} failed with {e.code}: {e.read().decode(errors='replace')}")


def launch(host, data, file_name, body):
    status, raw = send("POST", f"{host}/api/requests", json.dumps(body).encode(), "application/json")
    created = json.loads(raw)
    request_id = created["requestId"]
    uploads = created["uploads"]
    if not uploads:
        sys.exit(f"request {request_id} returned no upload slots")
    for upload in uploads:
        resource_id = upload["resourceId"]
        query = urllib.parse.urlencode({"fileName": file_name})
        url = f"{host}/api/requests/{request_id}/uploads/{resource_id}?{query}"
        status, _ = send("PUT", url, data, "application/octet-stream")
        if status != 204:
            sys.exit(f"upload {resource_id} of request {request_id} returned {status}")
    return request_id, [u["resourceId"] for u in uploads]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--file", required=True, type=Path)
    parser.add_argument("--pipeline", required=True, choices=sorted({c["pipeline"] for c in CODECS}))
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--from-seed", type=int, default=SEEDS[0])
    args = parser.parse_args()

    data = args.file.read_bytes()
    requests = list(plan(args.pipeline, args.from_seed))
    combinations = sum(len(c["dilutions"]) * STAGE_COMBINATIONS for c, _, _ in requests)
    jobs = sum(1 + 2 * len(c["dilutions"]) * STAGE_COMBINATIONS for c, _, _ in requests)
    print(f"requests: {len(requests)}, combinations: {combinations}, jobs: {jobs}", file=sys.stderr)

    print("request_id,resource_ids,codec,seed,dilutions")
    for codec, seed, body in requests:
        dilutions = " ".join(f"{d:g}" for d in codec["dilutions"])
        if args.dry_run:
            print(f"-,-,{codec['name']},{seed},{dilutions}")
            continue
        request_id, resource_ids = launch(args.host.rstrip("/"), data, args.file.name, body)
        print(f"{request_id},{' '.join(resource_ids)},{codec['name']},{seed},{dilutions}", flush=True)


if __name__ == "__main__":
    main()
