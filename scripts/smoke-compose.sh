#!/usr/bin/env bash
# Execute somente em projeto Compose descartável já iniciado e com base vazia.
set -euo pipefail
project=${1:?Informe o projeto Compose descartável}
ledger="http://127.0.0.1:${LEDGER_PORT:-8081}/v1/merchants/loja-demo/entries"
saldo="http://127.0.0.1:${CONSOLIDATOR_PORT:-8082}/v1/merchants/loja-demo/daily-balances/2026-12-01"
token=$(docker compose -p "$project" exec -T ledger dotnet FluxoCaixa.dll token loja-demo)
other=$(docker compose -p "$project" exec -T ledger dotnet FluxoCaixa.dll token outra-loja)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
request() {
  local expected=$1
  shift
  local code
  code=$(curl -sS -o "$tmp/body.json" -D "$tmp/headers" -w '%{http_code}' --max-time 5 "$@")
  if [[ "$code" != "$expected" ]]; then
    echo "HTTP esperado $expected; recebido $code" >&2
    cat "$tmp/body.json" >&2
    exit 1
  fi
}
request 401 "$ledger?date=2026-12-01"
request 403 "$ledger?date=2026-12-01" -H "Authorization: Bearer $other"
docker compose -p "$project" stop consolidator
curl -fsS "http://127.0.0.1:${LEDGER_PORT:-8081}/readyz"
body='{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"10000"}'
key=9bea7d4f-50e9-4949-ad25-0c5e04d467c8
request 201 -X POST "$ledger" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' -H "Idempotency-Key: $key" -d "$body"
id=$(jq -er '.id' "$tmp/body.json")
request 200 -X POST "$ledger" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' -H "Idempotency-Key: $key" -d "$body"
test "$(jq -er '.id' "$tmp/body.json")" = "$id"
grep -qi '^Idempotent-Replay: true' "$tmp/headers"
request 201 -X POST "$ledger" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' -H 'Idempotency-Key: 52dc976e-0c87-4c2c-8ca3-b0fbfc7490ce' \
  -d '{"businessDate":"2026-12-01","direction":"DEBIT","amountMinor":"2500"}'
docker compose -p "$project" start consolidator
deadline=$((SECONDS+60))
while (( SECONDS < deadline )); do
  if curl -fsS --max-time 3 "$saldo" -H "Authorization: Bearer $token" > "$tmp/body.json" 2>/dev/null \
      && jq -e '.creditsMinor == "10000" and .debitsMinor == "2500" and .entryCount == "2" and .closingBalanceMinor == "7500"' "$tmp/body.json" >/dev/null; then
    echo "Saldo conciliado após interrupção, com duas operações e efeito idempotente."
    cat "$tmp/body.json"
    exit 0
  fi
  sleep 1
done
echo "Saldo não convergiu em 60s." >&2
exit 1
