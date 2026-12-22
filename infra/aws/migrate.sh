#!/usr/bin/env bash
set -euo pipefail
# A credencial bootstrap é injetada pelo ECS somente nesta tarefa.
case "${1:-}" in
  ledger)
    psql -X -v ON_ERROR_STOP=1 -f /schema/ledger.sql
    psql -X -v ON_ERROR_STOP=1 <<'SQL'
\getenv ledger_password LEDGER_PASSWORD
\getenv relay_password RELAY_PASSWORD
SELECT 'CREATE ROLE ledger_app LOGIN' WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ledger_app') \gexec
SELECT 'CREATE ROLE relay_app LOGIN' WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'relay_app') \gexec
ALTER ROLE ledger_app PASSWORD :'ledger_password';
ALTER ROLE relay_app PASSWORD :'relay_password';
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO ledger_app, relay_app;
GRANT SELECT, INSERT ON ledger_entries, ledger_outbox TO ledger_app;
GRANT SELECT ON ledger_entries, ledger_outbox TO relay_app;
GRANT UPDATE (next_attempt_at, attempts, lease_token, delivered_at) ON ledger_outbox TO relay_app;
SQL
    ;;
  consolidation)
    psql -X -v ON_ERROR_STOP=1 -f /schema/consolidator.sql
    psql -X -v ON_ERROR_STOP=1 <<'SQL'
\getenv app_password CONSOLIDATOR_PASSWORD
SELECT 'CREATE ROLE consolidator_app LOGIN' WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'consolidator_app') \gexec
ALTER ROLE consolidator_app PASSWORD :'app_password';
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO consolidator_app;
GRANT SELECT, INSERT ON projection_inbox, daily_totals TO consolidator_app;
GRANT UPDATE ON daily_totals TO consolidator_app;
SQL
    ;;
  *) echo "Selecione ledger ou consolidation." >&2; exit 1 ;;
esac
