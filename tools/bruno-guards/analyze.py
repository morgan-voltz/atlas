# Vérifie le journal du faux serveur (mock_api.py) et, au besoin, le rapport JSON du CLI Bruno.
# Sort en erreur (code 1) dès qu'une attente n'est pas tenue. Utilisé par check.sh.
#
# Usage : python3 -I analyze.py <scénario> <journal.jsonl> <rapport.json>
#           [--received N] [--connects N] [--pi N] [--orphans N]
#           [--failed <fichier>]... [--passed <fichier>]...
import argparse
import json
import re
import sys

parser = argparse.ArgumentParser()
parser.add_argument("scenario")
parser.add_argument("journal")
parser.add_argument("report")
parser.add_argument("--received", type=int)
parser.add_argument("--connects", type=int)
parser.add_argument("--pi", type=int)
parser.add_argument("--orphans", type=int)
parser.add_argument("--failed", action="append", default=[])
parser.add_argument("--passed", action="append", default=[])
args = parser.parse_args()

with open(args.journal, encoding="utf-8") as f:
    requests = [json.loads(line) for line in f if line.strip()]

# Comptes créés (inscription 200) jamais supprimés (DELETE /account 204 avec un de leurs jetons).
registered, deleted = [], set()
for r in requests:
    if r["path"] == "/auth/register" and r["method"] == "POST" and r.get("status") == 200:
        registered.append((r.get("body") or {}).get("email"))
    if r["path"] == "/account" and r["method"] == "DELETE" and r.get("status") == 204:
        match = re.match(r"Bearer mock-(.*)-\d+$", r.get("auth") or "")
        if match:
            deleted.add(match.group(1))
orphans = [e for e in registered if e not in deleted]
connects = sum(1 for r in requests if r["path"] == "/inpi/connection" and r["method"] == "POST")
pi = sum(1 for r in requests if re.match(r"^/(trademarks|patents)(/|$)", r["path"]))

# Verdict par requête : « fail » si une erreur, un test ou une assertion a échoué (le champ `status`
# du rapport ne reflète que l'exécution de la requête), « skip » si elle a été sautée.
statuses = {}
try:
    with open(args.report, encoding="utf-8") as f:
        for result in json.load(f)[0]["results"]:
            checks_run = (result.get("testResults") or []) + (result.get("assertionResults") or []) \
                + (result.get("preRequestTestResults") or []) + (result.get("postResponseTestResults") or [])
            if result.get("status") == "skipped":
                verdict = "skip"
            elif result.get("status") == "error" or any(c.get("status") == "fail" for c in checks_run):
                verdict = "fail"
            else:
                verdict = "pass"
            statuses[result["test"]["filename"]] = verdict
except (OSError, ValueError, KeyError, IndexError):
    pass

checks = []
if args.received is not None:
    checks.append(("requêtes reçues", len(requests), args.received))
if args.connects is not None:
    checks.append(("POST /inpi/connection", connects, args.connects))
if args.pi is not None:
    checks.append(("appels PI", pi, args.pi))
if args.orphans is not None:
    checks.append(("comptes orphelins", len(orphans), args.orphans))
for name in args.failed:
    checks.append((f"statut de {name}", statuses.get(name), "fail"))
for name in args.passed:
    checks.append((f"statut de {name}", statuses.get(name), "pass"))

ok = all(actual == expected for _, actual, expected in checks)
print(f"[{'OK' if ok else 'ÉCHEC'}] {args.scenario}")
for label, actual, expected in checks:
    mark = "  " if actual == expected else "✗ "
    print(f"   {mark}{label} : {actual} (attendu {expected})")
if orphans and args.orphans is not None and len(orphans) != args.orphans:
    print(f"     orphelins : {orphans}")
sys.exit(0 if ok else 1)
