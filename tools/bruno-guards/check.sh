#!/usr/bin/env bash
# Tests de non-régression des gardes INPI et du nettoyage de la collection Bruno (bruno/), SANS l'API
# Atlas ni l'INPI : chaque scénario joue la collection avec le CLI Bruno 4.4.0 contre un faux
# serveur local (mock_api.py, aucun appel sortant), puis vérifie ce que le serveur a reçu (appels
# INPI simulés, comptes jetables orphelins) et le rapport du CLI (analyze.py).
#
# Les scénarios tournent sur une copie temporaire de bruno/ faite SANS bruno/.env : les vrais
# identifiants ne sont jamais lus ni envoyés au faux serveur, qui ne reçoit que des valeurs factices.
#
# Usage (depuis la racine du dépôt) : tools/bruno-guards/check.sh
# Prérequis : python3, node / npx (le CLI @usebruno/cli@4.4.0 est installé par npx au besoin).
# Port du faux serveur : BRUNO_GUARDS_PORT (défaut 5990). Code de sortie 1 au premier écart.
set -uo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
PORT="${BRUNO_GUARDS_PORT:-5990}"
FAKE_CREDENTIALS=(INPI_USERNAME=fake-user INPI_PASSWORD=fake-password)

# Aucune variable INPI réelle ni opt-in hérité du shell : chaque scénario pose les siennes.
unset INPI_USERNAME INPI_PASSWORD ATLAS_BRUNO_ALLOW_RNE ATLAS_BRUNO_ALLOW_PI

BRU_BIN="$(npx --yes -p @usebruno/cli@4.4.0 -c 'command -v bru' 2>/dev/null | tail -1)"
if [ -z "$BRU_BIN" ]; then
  echo "CLI Bruno 4.4.0 introuvable (npx --yes -p @usebruno/cli@4.4.0)." >&2
  exit 2
fi
export BRUNO_NODE_MODULES="$(cd "$(dirname "$BRU_BIN")/.." && pwd)"
BRU_JS="$BRUNO_NODE_MODULES/@usebruno/cli/bin/bru.js"

WORK="$(mktemp -d)"
mkdir -p "$WORK/bruno"
tar -C "$ROOT/bruno" --exclude=./.env -cf - . | tar -C "$WORK/bruno" -xf -
if [ -e "$WORK/bruno/.env" ]; then
  echo "Copie de bruno/.env détectée : arrêt." >&2
  rm -rf "$WORK"
  exit 2
fi

FAILED=0
TOTAL=0

# run_scenario <nom> <scénario JSON> <mode cli|standalone|notags> <env...> -- <attentes...> -- <arguments bruno run...>
run_scenario() {
  local name=$1 config=$2 mode=$3
  shift 3
  local envs=() expectations=()
  while [ "$1" != "--" ]; do envs+=("$1"); shift; done
  shift
  while [ "$1" != "--" ]; do expectations+=("$1"); shift; done
  shift

  local runner=(node "$BRU_JS")
  case "$mode" in
    standalone) runner=(node --require "$HERE/standalone-shim.js" "$BRU_JS") ;;
    notags) runner=(node --require "$HERE/notags-shim.js" "$BRU_JS") ;;
  esac

  local slug="scenario-$((TOTAL + 1))"
  printf '%s' "$config" > "$WORK/$slug.config.json"
  : > "$WORK/$slug.jsonl"
  python3 -I "$HERE/mock_api.py" "$PORT" "$WORK/$slug.jsonl" "$WORK/$slug.config.json" &
  local mock_pid=$!
  if ! timeout 10 bash -c "until curl -s -o /dev/null http://127.0.0.1:$PORT/__ready; do sleep 0.1; done"; then
    echo "Faux serveur injoignable sur le port $PORT." >&2
    kill "$mock_pid" 2>/dev/null
    exit 2
  fi
  (cd "$WORK/bruno" && env "${envs[@]}" "${runner[@]}" run "$@" \
    --env-var "baseUrl=http://127.0.0.1:$PORT" --reporter-json "$WORK/$slug.json" > "$WORK/$slug.txt" 2>&1)
  kill "$mock_pid" 2>/dev/null
  wait "$mock_pid" 2>/dev/null

  TOTAL=$((TOTAL + 1))
  if ! python3 -I "$HERE/analyze.py" "$name" "$WORK/$slug.jsonl" "$WORK/$slug.json" "${expectations[@]}"; then
    FAILED=$((FAILED + 1))
    echo "     sortie du CLI : $WORK/$slug.txt"
  fi
}

run_scenario "INPI Connect refusé (04, 16, 20) : un seul login, aucun compte orphelin" \
  '{"connect_status": 400}' cli "${FAKE_CREDENTIALS[@]}" ATLAS_BRUNO_ALLOW_RNE=1 -- \
  --connects 1 --orphans 0 -- \
  04-Companies 16-Company-Attachments 20-Company-Report --env Local --exclude-tags inpi-pi

run_scenario "Run racine sans --exclude-tags ni opt-in, identifiants présents : aucun appel INPI" \
  '{"connect_status": 204}' cli "${FAKE_CREDENTIALS[@]}" -- \
  --connects 0 --pi 0 --orphans 0 -- \
  -r --env Local

run_scenario "Opt-in PI, passerelle qui refuse : coupe-circuit après le premier appel PI" \
  '{"connect_status": 204, "pi_status": 400}' cli "${FAKE_CREDENTIALS[@]}" ATLAS_BRUNO_ALLOW_RNE=1 ATLAS_BRUNO_ALLOW_PI=1 -- \
  --pi 1 --orphans 0 -- \
  05-Trademarks 17-Patents --env Local

run_scenario "Refresh et défi 2FA refusés : les comptes sont quand même supprimés" \
  '{"refresh_status": 401, "verify2fa_status": 400}' cli -- \
  --orphans 0 -- \
  01-Auth 02-2FA 10-2FA-Flow --env Local

run_scenario "Logout qui ne révoque pas le refresh token : 09-Flows/07 échoue" \
  '{"revoke_on_logout": false}' cli -- \
  --failed "09-Flows/07 Refresh after logout (401).bru" --orphans 0 -- \
  09-Flows --env Local

run_scenario "Logout qui révoque le refresh token : 09-Flows/07 passe" \
  '{"revoke_on_logout": true}' cli -- \
  --passed "09-Flows/07 Refresh after logout (401).bru" --orphans 0 -- \
  09-Flows --env Local

run_scenario "Send isolé (app) : INPI Connect sans opt-in bloqué" \
  '{"connect_status": 204}' standalone "${FAKE_CREDENTIALS[@]}" -- \
  --received 0 -- \
  "03-INPI/03 INPI Connect.bru" --env Local

run_scenario "Send isolé (app) : requête PI sans opt-in bloquée" \
  '{"connect_status": 204}' standalone -- \
  --received 0 -- \
  "08-Scenarios/13 Trademarks (409).bru" --env Local

run_scenario "Send isolé (app) : 90-INPI-E2E-CI hors --env CI bloqué (garde du dossier)" \
  '{"connect_status": 204}' standalone "${FAKE_CREDENTIALS[@]}" ATLAS_BRUNO_ALLOW_RNE=1 -- \
  --received 0 -- \
  "90-INPI-E2E-CI/05 INPI Connect.bru" --env Local

run_scenario "Send isolé (app) : requête non gardée envoyée (témoin)" \
  '{"connect_status": 204}' standalone -- \
  --received 1 -- \
  "06-Search History/02 List.bru" --env Local

run_scenario "Sans req.getTags() (Bruno trop ancien) : requête bloquée" \
  '{"connect_status": 204}' notags -- \
  --received 0 -- \
  "06-Search History/02 List.bru" --env Local --sandbox developer

# Filet par URL : la copie perd les tags de deux requêtes INPI (dernier scénario : copie modifiée).
python3 -I - "$WORK/bruno" <<'EOF'
import io, re, sys
for name in ("08-Scenarios/13 Trademarks (409).bru", "03-INPI/03 INPI Connect.bru"):
    path = f"{sys.argv[1]}/{name}"
    text = io.open(path, encoding="utf-8").read()
    stripped = re.sub(r"  tags: \[\n(    .*\n)+  \]\n", "", text)
    assert stripped != text, name
    io.open(path, "w", encoding="utf-8").write(stripped)
EOF
run_scenario "Filet par URL : requête PI et INPI Connect sans tag sautées" \
  '{"connect_status": 204}' cli "${FAKE_CREDENTIALS[@]}" -- \
  --received 0 -- \
  "08-Scenarios/13 Trademarks (409).bru" "03-INPI/03 INPI Connect.bru" --env Local

echo
if [ "$FAILED" -eq 0 ]; then
  echo "$TOTAL scénarios, tous conformes."
  rm -rf "$WORK"
  exit 0
fi
echo "$TOTAL scénarios, $FAILED en échec (fichiers conservés dans $WORK)."
exit 1
