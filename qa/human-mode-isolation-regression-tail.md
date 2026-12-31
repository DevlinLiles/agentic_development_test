# Procedure Gate Specification — Human-Mode Isolation Regression Tail (task-12)

**Authored by:** task-11 (`task/01MB3WVAXTZQABYM976Y25QY54/qa`)
**Deliverable this gate closes out:** `server/tests/ChessMvp.Domain.Tests/GameServiceHumanModeIsolationTests.cs`
**Status:** SPECIFICATION ONLY — authored, not executed. Per the task-11 brief, the embedded
regression-tail execution is dispatched to this gate rather than run ad hoc inside the isolation
unit. **Do not treat anything below as already-observed evidence; every line is a to-verify item.**

---

## 1. Why this is a separate gate

The six isolation facts are deliberately *narrow*: each drives one scenario through the three
storage representations of "two humans" and compares a behavioral fingerprint. That narrowness is
what makes them a sharp regression tripwire, but it also means they cannot, by construction, tell
us anything about the code that surrounds them. Three specific blind spots remain, and each is
closed by a step below:

| # | Blind spot of the isolation unit | Closed by |
|---|---|---|
| B1 | The suite substitutes `IChessRulesEngine`, so it proves the *decision* to apply a ply is identical, not that a real legal move survives the real engine. | §3 |
| B2 | The suite composes its own `ServiceCollection`, so it proves the optional `IChessAi?` seam behaves correctly in *a* container, not in the production composition root. | §4 |
| B3 | The suite never touches a database, so `OpponentMode = null` is a hand-set property value, not an actual legacy NULL column round-trip. | §5 |

## 2. Pre-flight (blocking)

Confirm the isolation unit is present and green before starting the tail. If this fails, stop and
report — the tail is meaningless on top of a red isolation suite.

From `server/`:

```
dotnet test tests/ChessMvp.Domain.Tests/ChessMvp.Domain.Tests.csproj --nologo \
  --filter "FullyQualifiedName~GameServiceHumanModeIsolationTests"
```

**Expected:** `Failed: 0, Passed: 6, Skipped: 0, Total: 6`.

The six expected fact names, for exact count reconciliation:

1. `CreateGameAsync_WithAiWired_ExplicitHumanAndOmittedAreByteIdentical`
2. `JoinGameAsync_WithAiWired_AllThreeHumanRepresentationsAreByteIdentical`
3. `SubmitMoveAsync_WithAiWired_AllThreeRepresentationsAreByteIdenticalAndNeverConsultAi`
4. `CreateGameAsync_WithoutAi_ExplicitHumanAndOmittedAreByteIdentical`
5. `JoinGameAsync_WithoutAi_AllThreeHumanRepresentationsAreByteIdentical`
6. `SubmitMoveAsync_WithoutAi_AllThreeHumanRepresentationsAreByteIdentical`

A total of anything other than 6 means the filter matched more or fewer classes than intended
(fix the filter, do not reinterpret the result) or facts were added/removed without this spec
being updated.

## 3. Full domain suite (closes B1)

Run the entire `ChessMvp.Domain.Tests` project with no filter, from `server/`:

```
dotnet test tests/ChessMvp.Domain.Tests/ChessMvp.Domain.Tests.csproj --nologo
```

**Expected:** 0 failed, 0 skipped. The pass count is whatever the branch currently carries —
record it verbatim rather than asserting a stale literal, because the count legitimately moves as
sibling tasks land. Compare it against the count observed at the last known-green run and treat
any *drop* as a regression even if the run reports green (a test file failing to compile out of
the run is the usual cause).

This step is what covers the real `GerasimleoChessRulesEngineAdapter` and `HeuristicChessAi`
implementations, which the isolation unit substitutes out.

**Known-noise:** `NU1902`/`NU1903` warnings for `System.Security.Cryptography.Pkcs` 9.0.4 are
pre-existing and advisory-only. They are not restore or build failures. Do not fail the gate on
them and do not attempt to "fix" them here — that is out of scope for this gate.

## 4. API test suite (closes B2)

```
dotnet test tests/ChessMvp.Api.Tests/ChessMvp.Api.Tests.csproj --nologo
```

**Expected:** 0 failed. This exercises the production composition root (`Program.cs` /
`AddChessInfrastructure`), where the `IChessAi` registration actually lives. The isolation unit
builds its own container precisely so it can control whether an AI is wired; this step is the
counterweight proving that control was not masking a production-registration problem.

Also run the full solution to catch cross-project compile breaks:

```
dotnet test ChessMvp.slnx --nologo
```

## 5. Live bring-up and legacy-row verification (closes B3)

This is the only step that turns `OpponentMode = null` from a hand-set property value into an
observed database NULL. Bring up the standard local Development compose environment:

```
docker compose up -d
docker compose config   # sanity-check the resolved config before starting anything
```

Then verify, in this order — the order matters, because a migration that failed to apply makes
every later check fail for an uninteresting reason:

1. **Migration applied.** Startup logs should show the retry-wrapped `Migrate()` applying
   `20260707173738_InitialCreate` and `20260708090000_AddOpponentModeToGame`. Then confirm
   `__EFMigrationsHistory` contains a row whose `MigrationId` ends in `AddOpponentModeToGame`.
2. **Column shape.** `INFORMATION_SCHEMA.COLUMNS` for table `Games`, column `OpponentMode`:
   present, and nullable.
3. **Legacy rows stay NULL.** `SELECT COUNT(*) FROM Games WHERE OpponentMode IS NOT NULL` over
   the pre-seeded legacy rows must be **0** — no silent backfill. This is the database-level
   counterpart of the isolation unit's `Assert.Equal("NULL", legacyNull.StoredMode)`.
4. **NULL reads back as Human through the real stack.** Read a legacy game via the API and
   confirm the response reports `OpponentMode.Human` — the normalization, not a third "unknown"
   mode. This is the counterpart of `EffectiveMode()` in the isolation unit.
5. **Human game still behaves as a two-player game end-to-end.** Create a game via the API with
   the mode omitted, confirm Black is open and the game is waiting for a second player, then join
   it and confirm it goes Active. This is the live counterpart of facts 1 and 2.
6. **Rollback reversibility.** Downgrade to drop the column, confirm `OpponentMode` is gone from
   `INFORMATION_SCHEMA.COLUMNS`, then re-apply and confirm it returns. An irreversible migration
   is a defect regardless of how green the forward path is.

For steps 3 and 4 specifically: **seed a legacy row by hand** (an `INSERT` that omits
`OpponentMode` entirely, or a `NULL` explicit value) if the environment does not already contain
rows predating the column. Asserting "zero non-NULL rows" over an empty table is vacuous — the
same shared-drift trap the isolation unit guards against with its literal expected fingerprints.

## 6. Report-back format

The gate's output should state, per step: the command run, the verbatim result line, and
pass/fail. Any failure must name the failing step and the specific assertion that broke, and must
distinguish a **Human-mode isolation failure** (a behavioral divergence between the three
representations — the thing this whole chain exists to catch) from an **unrelated failure**
(anything else). Only the former blocks on this gate's own terms.

## 7. Explicitly out of scope for this gate

- Changing any production code. If the tail finds a genuine Human-mode divergence, report it —
  do not fix it inside the gate.
- The `NU1902`/`NU1903` advisory cleanup.
- Adding, removing, or renaming isolation facts. The count in §2 is the contract; if it needs to
  change, task-11's suite changes first and this spec is updated to match.
