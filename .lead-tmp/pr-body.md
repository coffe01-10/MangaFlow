## Summary

Implements the three P0 items from the market-research feature plan (`docs/market-research/功能计划建议.md`), strengthening the decision chain, asset layer, and ledger so they're provable to the outside and resilient to provider risk.

## Changes

**P0-1 Structured capability dimensions** — `ai_models.capabilities` JSON gains `edit_modes` (mask / instruction_region / whole_image_reference / in_image_text_edit) with legacy-bit fallback, `resolution_tiers` (authoritative over the legacy resolutions list), reserved media slots, and a unified `capability_sources` provenance map — all fail-closed (unknown = unsupported). `model_router` gates `PAGE_REGION_REGENERATE → mask`, `GET /models` serializes the new fields, and the frontend adds edit-mode filters, manual-add checkboxes, and disabled picker options for undeclared models. Alembic `20261005_32` is a documented no-op (JSON-only, read path fail-closed).

**P0-2 Model catalog lifecycle** — `ai_models` gains `lifecycle` (ACTIVE / DEPRECATED / EOL) and `sunset_at` via Alembic `20261005_33` (first CheckConstraint on the table, built with `batch_alter_table`, verified by upgrade→downgrade→re-upgrade round-trip). EOL provenance lives in a hand-maintained `services/model_sunsets.py` map. Router refuses DEPRECATED/EOL dispatch for new-artifact task kinds (409 with successor hint), lets derived maintenance tasks pass with a WARN log, and excludes non-ACTIVE rows from AUTO at the SQL filter. Discovery sync stamps sunset rows without reviving them; health checks skip EOL. Frontend folds retired models into a default-hidden group with sunset badges and migration hints.

**P0-3 Export provenance pack** — new `services/export_provenance.py` aggregates per-page sanitized provenance (adoption records, manual_text_confirmed, five-category checks honestly marked NOT_RUN, source segment ranges, prompt version + checksum, model identity) and generates disclosure text per KDP/Steam terms or a "no platform endorsement" generic template. PNG ZIP gets `provenance.json` + `disclosure-*.txt` members; PDF downloads repackage into `{stem}-with-provenance.zip`. `ExportRequest` accepts `include_provenance` / `disclosure_platform` (folded into the idempotency key). Export desk gains a provenance toggle and platform selector.

Also commits the six market-research docs under `docs/market-research/` that the spec references.

## Testing

- `npm run check:fast` — pass
- `npm run check` — pass (incl. production web build)
- Targeted suites: 199 pytest passed for capability dimensions; lifecycle migration round-trip verified; 15 new provenance tests + 79 export-related passed; 719 vitest passed; ruff / eslint / tsc clean
- Independent review of the full `git diff master` — one major + four minor issues found, all fixed with regression tests (`a271d1e1`)

## Not covered / follow-ups

- Playwright e2e not run (needs local web/API servers)
- Real Vertex/provider calls not verified (repo policy excludes them to prevent cost)
- PostgreSQL migration path validated by SQLite round-trip + parity test only; no live-PG check
- 4 pre-existing pytest failures on master (`test_director_commands` ×1, `test_candidate_lineage` ×3) reproduce on a clean tree — unrelated
- `MODEL_SUNSETS` ships empty by design; first real entry needs a maintainer to verify a provider announcement
- Disclosure template copy is research-based drafting, not legal-review text — needs lead sign-off
- `showRetired` filter has backend/filter support but no UI switch yet
