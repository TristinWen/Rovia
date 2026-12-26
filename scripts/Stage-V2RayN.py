"""Stage supported v2rayN profiles via Rovia stdin. Never edits the source or activates a proxy."""
import argparse
import json
import os
from pathlib import Path
import sqlite3
import subprocess
from urllib.parse import quote, urlencode
import uuid


def require(condition, message):
    if not condition:
        raise ValueError(message)


def profile(row):
    extra = json.loads(row["ProtoExtra"] or "{}")
    transport = json.loads(row["TransportExtra"] or "{}")
    auth = row["Password"] or row["Id"]
    host = row["Address"]
    require(auth and host and all(c.isalnum() or c in ".-:" for c in host), "invalid endpoint")
    require(not any(row.get(k) for k in ("Finalmask", "EchConfigList", "Cert", "Mldsa65Verify",
                                         "PreSocksPort", "MuxEnabled", "VerifyPeerCertByName")),
            "unsupported authentication or transport settings")
    if ":" in host:
        host = "[" + host + "]"
    insecure = str(row["AllowInsecure"]).lower() == "true"
    options = {"sni": row["Sni"]}
    if row["ConfigType"] == 5:
        require(row["Network"] in ("raw", "tcp", "ws") and row["StreamSecurity"] in ("tls", "reality")
                and not insecure and not row.get("CertSha") and not row.get("Alpn")
                and extra.get("VlessEncryption") in (None, "", "none")
                and transport.get("RawHeaderType") in (None, "", "none"), "unsupported VLESS profile")
        uuid.UUID(auth)
        protocol = "vless"
        options.update(security=row["StreamSecurity"], fp=row["Fingerprint"], pbk=row["PublicKey"],
                       sid=row["ShortId"], flow=extra.get("Flow") or row.get("Flow"))
        if row["StreamSecurity"] == "reality":
            require(options["pbk"] and options["sni"], "incomplete Reality settings")
        if row["Network"] == "ws":
            options.update(type="ws", host=transport.get("Host") or row.get("RequestHost"),
                           path=transport.get("Path") or row.get("Path"))
    elif row["ConfigType"] == 7:
        require(not insecure or row.get("CertSha"), "unpinned insecure HY2")
        protocol = "hysteria2"
        options.update(pinSHA256=row.get("CertSha"), alpn=row.get("Alpn"),
                       mport=extra.get("Ports") or row.get("Ports"))
        if extra.get("SalamanderPass"):
            options.update({"obfs": "salamander", "obfs-password": extra["SalamanderPass"]})
    else:
        raise ValueError("unsupported node type")
    query = urlencode({k: v for k, v in options.items() if v}, quote_via=quote)
    return (f"{protocol}://{quote(auth, safe='')}@{host}:{int(row['Port'])}?"
            + query + "#" + quote(row["Remarks"] or "", safe=""))


def stage(source, destination, cli):
    require(not destination.exists(), "choose a fresh staging directory")
    gui = json.loads((source / "guiNConfig.json").read_text(encoding="utf-8-sig"))
    with sqlite3.connect((source / "guiNDB.db").resolve().as_uri() + "?mode=ro", uri=True) as db:
        db.row_factory = sqlite3.Row
        db.execute("BEGIN")
        require(not db.execute("SELECT 1 FROM SubItem LIMIT 1").fetchone(),
                "import subscriptions separately before staging")
        nodes = [dict(r) for r in db.execute("SELECT * FROM ProfileItem")]
        rules = [dict(r) for r in db.execute("SELECT * FROM RoutingItem ORDER BY Sort")]
    active = [r for r in rules if r["IsActive"]]
    require(len(active) == 1 and active[0]["Enabled"], "select one active routing profile")
    require(len({r["Remarks"] for r in rules}) == len(rules), "duplicate routing names")
    require(sum(n["IndexId"] == gui["IndexId"] for n in nodes) == 1, "missing active node")
    links = [profile(n) for n in nodes]
    destination.mkdir(parents=True)
    env = dict(os.environ, ROVIA_DATA_DIR=str(destination.resolve()))

    def send(args, data):
        result = subprocess.run([str(cli.resolve()), *args, "--stdin", "--json"], input=data.encode("utf-8"),
                                capture_output=True, timeout=20, env=env)
        require(result.returncode == 0, "Rovia refused staged " + args[0])
        return json.loads(result.stdout)["result"]

    for r in rules:
        saved = send(["rules", "apply" if r["IsActive"] else "save"], json.dumps(r))
        require(saved["enabled"] == sum(x.get("Enabled", True) for x in json.loads(r["RuleSet"])),
                "rule count mismatch")
    for link in links:
        send(["import"], link)
    catalog = json.loads((destination / "nodes.json").read_text(encoding="utf-8-sig"))
    require(len(catalog) == len(nodes) and all(
        not value or value.startswith("dpapi:v1:") for n in catalog for value in n["Credentials"].values()),
        "unexpected credential storage")
    selected = next(i for i, n in enumerate(nodes) if n["IndexId"] == gui["IndexId"])
    require(catalog[selected]["Host"] == nodes[selected]["Address"], "unexpected catalog ordering")
    (destination / "selection.json").write_text(json.dumps({"id": catalog[selected]["Id"]}), encoding="ascii")
    print("Staged", len(nodes), "nodes,", len(rules), "policies,", len(json.loads(active[0]["RuleSet"])),
          "active rows. Original configuration unchanged.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("source", "destination", "cli"):
        parser.add_argument(key, type=Path)
    args = parser.parse_args()
    try:
        stage(**vars(args))
    except Exception as exc:
        # Never print exception text or the contents of a row.
        print("Staging stopped:", type(exc).__name__, "at line", __import__("traceback").extract_tb(exc.__traceback__)[-1].lineno)
        raise SystemExit(1)
