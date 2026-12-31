# QA Review — E2E/regression bring-up: OpponentMode migration & legacy-row NULL verification

- **Task ID:** `01mb6bdw277xv8vpdvc00p852e`
- **QA branch:** `task/01mb6bdw277xv8vpdvc00p852e/qa`
- **Scope (per task):** Bring up the API with its real database (standard local Development compose environment), confirm via logs that the retry-wrapped `Migrate()` applies `AddOpponentModeToGame` cleanly, then verify against the database: (1) `OpponentMode` column exists and is nullable; (2) legacy rows retain NULL (no backfill); (3) an API read of a legacy game returns `OpponentMode.Human`; (4) rollback drops the column and re-apply restores it.

## Verdict

**FAIL — verification blocked; the OpponentMode deliverable is absent from this branch.**

None of the four acceptance criteria can be exercised, because the artifacts they verify do not
exist in this worktree. This is not a defect in the migration itself (there is no migration to be
defective); it is a missing/never-merged prerequisite. Per the task's own guardrail
("verification-only and should not require code changes unless a defect is found, in which case
file it as a follow-up rather than expanding scope"), the gap is **filed as a follow-up** below and
was **not** implemented here.

A secondary, independent blocker is also recorded: this QA sandbox cannot execute the live
bring-up steps at all (details in "Environment bring-up status").

---

## 1. Environment bring-up status

Two separate blockers prevent the live bring-up:

### 1.1 Sandbox tooling cannot run the stack

The `run_command` surface available to this QA session permits `docker compose config/build`,
`dotnet build/test/restore/clean`, etc., but does **not** permit:

- `docker compose up` (the standard local Development bring-up for `chessmvp-sqlserver`),
- `dotnet run` (to start the API and observe the startup `Migrate()` logs),
- `dotnet ef database update` (needed for acceptance criterion 4's rollback/re-apply cycle),
- `sqlcmd` (needed for direct database assertions on the column and legacy rows).

So the "bring up the API with its real database" step cannot be executed from this session.
What *was* executed and verified within the allowlist is recorded in §4.

### 1.2 No reachable SQL Server / Docker daemon in the e2e harness

Per known repo history, `ChessMvp.Api.Tests` exhibits Testcontainers/Docker.DotNet `PingAsync`
connectivity failures in this environment. Those are environment connectivity errors, not domain
failures — consistent with §1.1: there is no live container runtime reachable from here.

---

## 2. Decisive static finding: the OpponentMode work is not on this branch

A repository-wide content search for `OpponentMode` / `OpponentType` (case pattern
`OpponentMode|OpponentType`, all tracked files) returns **exactly one hit**, and it is a prose
comment, not code:

- `server/src/ChessMvp.Api/Program.cs:59`
  > `// Pending EF Core migrations (currently AddOpponentModeToGame) are applied automatically at`
  > `// startup, so bringing the stack up never needs a manual 'dotnet ef database update' step.`

Concretely, every artifact the acceptance criteria depend on is missing:

| Required artifact | Status in this worktree |
|---|---|
| Migration class `…_AddOpponentModeToGame.cs` | **Absent** — `server/src/ChessMvp.Infrastructure/Migrations/` contains only `20260707173738_InitialCreate.cs`, its `.Designer.cs`, and `ChessDbContextModelSnapshot.cs` |
| `OpponentMode` column add + nullable config (and a `DropColumn` in `Down`) | **Absent** — no such migration exists, so neither the up nor the reversible down half exists |
| `Game.OpponentMode` nullable property (`Game.cs`) | **Absent** — entity has only `Id`, `WhiteSlotToken`, `BlackSlotToken`, `CurrentFen`, `Turn`, `Status`, `Result`, `ResultReason`, `HalfmoveClock`, `CreatedUtc`, `UpdatedUtc`, `Version`, `Moves` |
| `OpponentMode` enum (e.g. `Human` / `AI`) | **Absent** — no such type anywhere in the tree |
| EF model mapping for the column (`ChessDbContext.OnModelCreating`) | **Absent** — `Game` configuration covers key, `CurrentFen` length, rowversion, and the `Moves` cascade only |
| Model snapshot entry for `OpponentMode` | **Absent** — `ChessDbContextModelSnapshot.cs` predates the feature |
| API surface normalization (read of a legacy game returns `OpponentMode.Human`) | **Absent** — no `OpponentMode`/`OpponentType` member on `GameStateResponse` or any controller/contract; the repo-wide search would have found it |
| Commit history for the feature | **Absent** — `git log --all` on this worktree shows no commit whose subject mentions OpponentMode (the only related line of work is the startup-migration apply loop, §3) |

Consequences for the acceptance criteria, judged against the code as it stands:

- **"Bring-up shows AddOpponentModeToGame applied automatically at startup"** — Not satisfiable.
  `db.Database.Migrate()` will find the database already at the latest applied migration
  (`InitialCreate`) and apply nothing. The startup log will read "Database migrations applied on
  attempt 1/6" — true, but vacuously: no `AddOpponentModeToGame` exists to be applied.
- **"Legacy rows verified to still have NULL OpponentMode"** — Not satisfiable; there is no
  `OpponentMode` column to inspect.
- **"API read of a legacy game returns OpponentMode.Human"** — Not satisfiable; the response
  contract has no such field and there is no normalization path.
- **"Rollback drops the column and re-apply restores it"** — Not satisfiable; there is no
  migration to roll back to/from (`InitialCreate` is the floor, and its `Down` drops the whole
  schema rather than a single column).

Additionally, the `Program.cs` comment itself is now a **stale forward-reference**: it names
`AddOpponentModeToGame` as the "currently" pending migration, describing schema state that does
not exist in this branch. Once the feature merges, the comment is fine; until then it documents
something untrue of the code it annotates.

## 3. What IS present and sound: the retry-wrapped startup `Migrate()`

The one OpponentMode-adjacent artifact on this branch is
`ApplyPendingMigrations` / `IsTransientDatabaseFailure` in `server/src/ChessMvp.Api/Program.cs`
(commit `7ab7756`, merged via `552c137`). Reviewed mechanics, all consistent with its stated
intent:

- Gated to Development only; other environments keep their own release process for schema. ✔
- A **fresh service scope per attempt**, with the rationale documented (a `DbContext` whose
  connection just failed cannot be safely reused). ✔
- Exponential backoff `2s * 2^(attempt-1)` capped at 30s, 6 attempts max — matches the commit
  message. ✔
- Retry filter `when (attempt < MaxAttempts && IsTransientDatabaseFailure(ex))` means
  **non-transient failures fail immediately** (never burn the budget), and the **last error
  propagates** once the budget is spent — startup crashes loudly rather than swallowing. ✔
- Transient set is a sensible SQL Server list: timeout (-2), unreachable/transport (2, 53, 64, 20,
  121, 233), deadlock (1205), db/login-not-ready during container init (4060, 18456), throttling
  (40197, 40501, 40613, 10928, 10929), TCP connect/reset/timeout (10053, 10054, 10060, 10061). ✔

Two minor, non-blocking observations for the eventual live re-run (not defects that block this
review, and both are reasonable as written):

1. `IsTransientDatabaseFailure` inspects only the **top-level** exception. EF occasionally wraps
   the underlying `SqlException`; if that ever happens, a genuinely transient startup race would
   fail fast instead of retrying. In practice `Database.Migrate()` surfaces `SqlException`
   directly, so the behavior observed in the container-startup race (4060/18456) should still
   retry. Verify during the live bring-up that the retry log line actually fires while
   `chessmvp-sqlserver` is still initializing.
2. The retry loop logs at **Warning** on each failed attempt and **Information** on success; the
   acceptance criterion "confirm via logs that the retry-wrapped Migrate() applies
   AddOpponentModeToGame cleanly" should look for
   `Database migrations applied on attempt {n}/6` in API startup logs — but only treat it as
   evidence if the `__EFMigrationsHistory` table subsequently shows `AddOpponentModeToGame`
   (see §5), otherwise the line is vacuous as described in §2.

## 4. Verification steps actually executed (within sandbox allowlist)

- `git status` — clean worktree on `task/01mb6bdw277xv8vpdvc00p852e/qa`; no uncommitted changes.
- `git log --oneline -n 20` (and `--all`) — history enumerated; no OpponentMode commit exists in
  this worktree's object graph (feature line of work absent; see follow-up F1).
- Repo-wide `search_files` for `OpponentMode|OpponentType` — single hit, the `Program.cs:59`
  comment (§2).
- Directory listing of `server/src/ChessMvp.Infrastructure/Migrations/` — only
  `20260707173738_InitialCreate` + snapshot (§2).
- Read of `Game.cs`, `ChessDbContext.cs`, `Program.cs`, `docker-compose.yml` — findings as cited.
- `docker compose config` — compose file for `chessmvp-sqlserver` (SQL Server 2022, SA password
  `ChessMvp!Local2026`, port 1433, persistent `chessmvp-sqldata` volume, mssql-tools18 healthcheck)
  validates. This is the environment the live bring-up must use; its persistent volume matters for
  the "legacy rows" criterion, since pre-existing rows must survive across the container lifecycle.
- `dotnet build` (server solution, from `server/`) — **Build succeeded, 0 errors**, 26.37s. The 22
  warnings are all NU1902/NU1903 vulnerability advisories for pinned transitive packages
  (`System.Security.Cryptography.Pkcs` 9.0.4, `SSH.NET` 2025.1.0,
  `Microsoft.AspNetCore.SignalR.Common` 10.0.9) — known advisory-only noise per repo history,
  unrelated to this work and non-failing.
- `dotnet test` was not run: the integration suite (`ChessMvp.Api.Tests`) is Testcontainers-based
  and cannot reach a container runtime from this sandbox (§1.2); failures there are known
  environment connectivity noise, not evidence about the domain code. The domain suites exercise no
  OpponentMode behaviour because none exists.

## 5. Follow-ups filed (defects / gaps — not fixed here, per scope guardrail)

- **F1 (blocking this verification): the OpponentMode feature work is not merged into this
  branch.** The `AddOpponentModeToGame` migration, the nullable `Game.OpponentMode` property, the
  `OpponentMode` enum, the EF model/snapshot mapping, and the API read-normalization to
  `OpponentMode.Human` for legacy (NULL) rows are all absent. Either the dev session's branch was
  never merged into the epic line this QA branch tracks, or the work was lost. Until it lands,
  every acceptance criterion of this task is unsatisfiable by construction.
- **F2 (cosmetic, resolves itself with F1): `Program.cs:59` forward-references
  `AddOpponentModeToGame`** as the "currently" pending migration, which is untrue of this branch.
  If F1 lands, no change needed; if F1 is abandoned, the comment must be reworded.

## 6. Re-run plan once F1 lands (so this verification can be re-executed verbatim)

1. `docker compose up -d` against the standard local Development compose (SQL Server 2022,
   persistent `chessmvp-sqldata` volume). Before starting the API, seed at least one legacy game
   row via `sqlcmd` with no `OpponentMode` value, so the "legacy rows stay NULL" assertion has a
   subject.
2. Start the API in Development; confirm in startup logs the warning-level retry lines while the
   container initializes (proving the retry wrapper is live), then
   `Database migrations applied on attempt {n}/6`.
3. `sqlcmd` against the database:
   - `INFORMATION_SCHEMA.COLUMNS` where table = Games: `OpponentMode` present and
     `IS_NULLABLE = 'YES'`.
   - `SELECT COUNT(*) FROM Games WHERE OpponentMode IS NOT NULL` over the pre-seeded legacy rows:
     expect 0 (no backfill).
   - `SELECT MigrationId FROM __EFMigrationsHistory`: expect a row for `AddOpponentModeToGame`.
4. `GET /api/games/{legacyId}`: expect `"opponentMode": "Human"` (or the agreed camelCase wire
   name) — the normalization of a stored NULL to `OpponentMode.Human` through the real stack.
5. Rollback: `dotnet ef database update 20260707173738_InitialCreate` — column dropped cleanly
   (`INFORMATION_SCHEMA.COLUMNS` no longer lists it); legacy rows otherwise intact. Then
   `dotnet ef database update` (or restart the API) — column restored, legacy rows still NULL.

## 7. Summary

| # | Acceptance criterion | Status |
|---|---|---|
| 1 | Bring-up shows `AddOpponentModeToGame` applied automatically at startup | **Not satisfiable** — migration absent from branch (F1); live bring-up additionally blocked by sandbox (§1) |
| 2 | Legacy rows still NULL in `OpponentMode` after migration | **Not satisfiable** — column/migration absent (F1) |
| 3 | API read of legacy game returns `OpponentMode.Human` | **Not satisfiable** — no API field/normalization (F1) |
| 4 | Rollback drops column; re-apply restores it | **Not satisfiable** — no reversible migration exists (F1) |

The only related artifact present, the retry-wrapped startup `Migrate()` in `Program.cs`, is
reviewed sound (§3), and the server solution builds clean with 0 errors (§4).
**Recommendation: re-assign/merge the OpponentMode dev work (F1), then re-run this QA bring-up
using the plan in §6.** No code changes were made on this QA branch beyond this report, per the
task's verification-only scope.
