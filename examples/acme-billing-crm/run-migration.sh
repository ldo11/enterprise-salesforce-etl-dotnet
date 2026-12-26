#!/usr/bin/env bash
# =============================================================================
# Acme Legacy SaaS Billing CRM -> Salesforce Bulk API 2.0 Reference Runner
# Executes the complete config-only pipeline (zero Acme-specific C# code) in
# deterministic Mock dry-run mode using local .migration-state/ storage.
# =============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
WORK_DIR="${REPO_ROOT}/migration-work/acme-billing-crm"
STATE_DIR="${REPO_ROOT}/.migration-state"

mkdir -p "${WORK_DIR}"

echo "[1/6] Scanning PostgreSQL DDL -> inventory.json"
dotnet run --project "${REPO_ROOT}/src/Etl.Worker" -- scan \
  --ddl "${SCRIPT_DIR}/schema.sql" \
  --out "${WORK_DIR}/inventory.json"

echo "[2/6] Generating Markdown database specification -> db-schema-doc.md"
dotnet run --project "${REPO_ROOT}/src/Etl.Worker" -- doc \
  --inventory "${WORK_DIR}/inventory.json" \
  --out "${WORK_DIR}/db-schema-doc.md"

echo "[3/6] Validating approved mapping.yaml & generating Salesforce metadata plan"
dotnet run --project "${REPO_ROOT}/src/Etl.Worker" -- validate-mapping \
  --inventory "${WORK_DIR}/inventory.json" \
  --mapping "${SCRIPT_DIR}/mapping.yaml" \
  --out-metadata-plan "${WORK_DIR}/salesforce-metadata-plan.md" \
  --require-approved

echo "[4/6] Running pre-load DQ-01..DQ-10 checks & API/storage budget plan"
dotnet run --project "${REPO_ROOT}/src/Etl.Worker" -- plan \
  --inventory "${WORK_DIR}/inventory.json" \
  --mapping "${SCRIPT_DIR}/mapping.yaml" \
  --seed-json "${SCRIPT_DIR}/seed-data.json" \
  --out "${WORK_DIR}/dq-report.json"

echo "[5/6] Executing 5-step Bulk API 2.0 Mock dry-run (Account Pass 1/2 -> Contact -> Opportunity -> Case)"
dotnet run --project "${REPO_ROOT}/src/Etl.Worker" -- run \
  --mapping "${SCRIPT_DIR}/mapping.yaml" \
  --mock \
  --seed-json "${SCRIPT_DIR}/seed-data.json" \
  --state-dir "${STATE_DIR}"

echo "[6/6] Rendering zero-PII reconciliation report & formula-safe DLQ CSV"
dotnet run --project "${REPO_ROOT}/src/Etl.Worker" -- reconcile \
  --run-dir "${STATE_DIR}/acme-billing-crm" \
  --out "${WORK_DIR}/reconciliation-report.md" \
  --out-dlq-csv "${WORK_DIR}/dlq-safe.csv"

echo "Completed Acme Billing CRM dry-run. Reports written to: ${WORK_DIR}"
