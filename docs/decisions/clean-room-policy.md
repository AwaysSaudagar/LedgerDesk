# LedgerDesk — Clean-Room Intellectual Property & Repository Hygiene Policy

**Policy ID:** `CRP-001`  
**Status:** **MANDATORY (Active Across All Phases)**  
**Repository:** `https://github.com/AwaysSaudagar/LedgerDesk` (`C:\LedgerDesk_repo\LedgerDesk`)

---

## 1. Purpose

LedgerDesk is an **independently designed and independently implemented** offline-first Windows desktop accounting application built on `.NET 10`, `WPF`, and `SQLite`. This policy defines strict clean-room boundaries so that the LedgerDesk repository remains free of proprietary third-party code, schemas, binaries, assets, and raw reverse-engineering artifacts.

---

## 2. Strictly Prohibited Materials

The following materials MUST **NEVER** be copied, committed, or referenced as implementation templates inside `LedgerDesk`:

1. Proprietary third-party executables, DLLs, installers, Electron archives (`*.asar`), or extracted JavaScript/Kotlin bundles.
2. Proprietary third-party source code, decompiled code, obfuscated module names, raw bundle offsets, or reverse-engineering evidence dumps (`*-evidence.json`).
3. Original third-party database files (`*.vyp`, sandbox clones of third-party schemas) or reverse-engineered third-party table definitions (`kb_*` tables, etc.).
4. Third-party UI assets, icons, templates, branding, or proprietary resources.
5. Any credentials, API keys, tokens, licensing mechanisms, authentication code, or real customer/business records.
6. Temporary binary SQLite databases (`*.db`, `*.db-wal`, `*.db-shm`, `*.sqlite`), backup archives (`*.abak`), IDE caches (`.vs/`), or scratch Python scripts.

---

## 3. Permitted Contents in This Repository

1. Independently authored LedgerDesk architecture, numeric, accounting, FIFO, tax, backup/restore, database DDL, and test specifications (`docs/`).
2. Independently authored LedgerDesk C#, XAML, SQL migrations, and xUnit tests (`src/`, `tests/` — authorized only after Phase 8 Milestone 1 approval).
3. Sanitized historical audit records (`docs/audit-history/`) preserved strictly for governance traceability, stripped of proprietary internal module identifiers and raw IDE logs, and explicitly marked as historical evidence rather than current sign-off.

---

## 4. Verification Controls

- `.gitignore` blocks `.vs/`, `bin/`, `obj/`, `*.db*`, `*.sqlite*`, `*.abak`, `*.log`, and local secret files.
- Before any commit or release, verify `git status` and diff contents contain zero prohibited third-party artifacts or binary databases.
- Statutory tax formulas and export formats (GST, GSTR-1/3B, TDS/TCS) must be grounded in official government/CBIC/GSTN/CBDT documentation and verified by a qualified Chartered Accountant / GST practitioner prior to client use.

