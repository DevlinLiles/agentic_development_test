# QA Subtask Report: Human-Path Regression Verification (GameService)

**Branch:** `task/01mb6effyp4jvs4h0ds3bdbk0r/qa`
**Subject under verification:** `server/src/ChessMvp.Domain/Services/GameService.cs`
**Change under review:** sub-1 "computer-mode" changes, commit `14e04d5` ("Complete GameService computer-mode branch and OpponentMode join guard")
**Verdict:** **PASS** — Human path preserved statement-for-statement; no human-mode behavioral regressions found.

---

## 1. Identifying the correct pre-change baseline

The sub-1 commit `14e04d5` was merged into the epic branch via merge commit `757eb96`.
Its parent on the epic branch is `96995d2`, so:

- **Pre-change (last committed pre-sub-1) version:** `96995d2:server/src/ChessMvp.Domain/Services/GameService.cs` (blob `3449bbb`)
- **Post-change version:** `HEAD:server/src/ChessMvp.Domain/Services/GameService.cs` (blob `097ed0f`)
- `git diff 14e04d5 HEAD -- server/src/ChessMvp.Domain/` is **empty**, confirming no further Domain-layer edits landed after sub-1 (HEAD's Domain layer is exactly sub-1's).

An earlier candidate baseline (`8073143`, the previous change to this file) was rejected: that commit carried an unrelated `IChessAi? _chessAi` constructor seam and a prior, differently-worded computer branch that sub-1 deliberately removed. Diffing against it would attribute unrelated history to sub-1. `96995d2` is the true immediate pre-change state.

## 2. Statement-level diff of the Human path

`git diff 96995d2 HEAD -- server/src/ChessMvp.Domain/Services/GameService.cs` yields exactly four hunks.
Every removed/changed line in those hunks is confined to the **Computer** branch or its comments.
**No Human-path statement was added, removed, or reordered.**

### 2.1 `CreateGameAsync` — Human path is byte-identical

The only signature change is the additive, overload-compatible parameter:

```diff
-public async Task<Game> CreateGameAsync()
+public async Task<Game> CreateGameAsync(OpponentMode opponentMode = OpponentMode.Human)
```

`OpponentMode.Human` is the default, so every pre-existing call site (`CreateGameAsync()`) and the
`IGameService` contract resolve to identical behavior. This is a signature widening, not a behavioral edit.

The remainder of `CreateGameAsync`'s Human statements are **unchanged and in unchanged order**:

| # | Pre-change statement (`96995d2`) | Present at `HEAD` unchanged? |
|---|---|---|
| 1 | `var now = DateTime.UtcNow;` | ✅ identical |
| 2 | `var game = new Game { ... }` initializer — `Id`, `WhiteSlotToken`, `BlackSlotToken = null`, `CurrentFen = ChessConstants.StartingFen`, `Turn = PlayerColor.White`, `Status = GameStatus.WaitingForPlayer2`, `HalfmoveClock = 0`, `CreatedUtc = now`, `UpdatedUtc = now` | ✅ identical (all 9 initializers, same order) |
| 3 | `await _repository.AddAsync(game);` | ✅ identical |
| 4 | `await _repository.SaveChangesAsync();` | ✅ identical |
| 5 | `return game;` | ✅ identical |

**Critical invariant — Human-mode fall-through:** the new block is a guarded `if (opponentMode == OpponentMode.Computer)`. For `OpponentMode.Human` the condition is false, so the entire block (including `game.BlackSlotToken = Guid.NewGuid()` and `game.Status = GameStatus.Active`) is skipped and execution falls straight through to statement 3 (`AddAsync`). The `Game` initializer still sets `BlackSlotToken = null` and `Status = GameStatus.WaitingForPlayer2`, and nothing in the Human path reassigns them. The Human-mode resulting state is therefore identical to pre-change: Black seat empty, `WaitingForPlayer2`.

The only *additions* inside the Human path region are the `if` guard itself plus an explanatory comment — zero net statements on the Human path.

### 2.2 `JoinGameAsync` — join logic preserved

Pre-change join sequence (`96995d2`), verified present at `HEAD` verbatim:

| # | Pre-change statement | Present at `HEAD` unchanged? |
|---|---|---|
| 1 | `var game = await _repository.GetByIdAsync(gameId) ?? throw new GameNotFoundException(gameId);` | ✅ identical |
| 2 | `if (game.BlackSlotToken is not null \|\| game.Status != GameStatus.WaitingForPlayer2)` → `throw new GameNotActiveException("This game already has two players or is no longer accepting joins.");` | ✅ identical (condition, operator, message) |
| 3 | `game.BlackSlotToken = Guid.NewGuid();` | ✅ identical |
| 4 | `game.Status = GameStatus.Active;` | ✅ identical |
| 5 | `game.UpdatedUtc = DateTime.UtcNow;` | ✅ identical |
| 6 | `await _repository.SaveChangesAsync();` | ✅ identical |
| 7 | `if (_notifier is not null)` → `await _notifier.NotifyGameUpdatedAsync(game);` | ✅ identical |
| 8 | `return game;` | ✅ identical |

sub-1 **prepends** a single new guard ahead of statement 2:

```csharp
if (game.OpponentMode == OpponentMode.Computer)
{
    throw new GameNotActiveException("This game is against the computer opponent and cannot be joined by another player.");
}
```

**Human-mode reachability analysis of the new guard:** `Game.OpponentMode` is `OpponentMode?` with a
`Human` default (`Game.cs:24`). A Human game is created by `CreateGameAsync` with the discriminator
left at its `Human` default, so `game.OpponentMode == OpponentMode.Computer` evaluates **false** for
every Human game and the guard is a no-op — control flows into the untouched pre-existing statement 2.
Null (legacy pre-column rows) also fails the equality against the `Computer` enum member, so legacy
Human games join exactly as before.

**Behavioral-equivalence note (not a Human-path divergence):** sub-1 also changed the guard's
comparison from the older `(game.OpponentMode ?? OpponentMode.Human) == OpponentMode.Computer`
to the shorter `game.OpponentMode == OpponentMode.Computer`. These are semantically identical for
nullable-enum equality: `null == OpponentMode.Computer` is false, and
`(null ?? Human) == Computer` is also false; for any non-null value the two expressions coincide.
This is confined to the Computer guard and cannot alter Human behavior. The 409
(`GameNotActiveException`) mapping is likewise unchanged in type.

### 2.3 Rest of the class

`GetGameAsync`, `SubmitMoveAsync`, `GetMoveHistoryAsync`, `ResolveSlotToken`, and
`ParseHalfmoveClock` do **not appear in the diff at all** — they are byte-identical to the
pre-change committed version. The constructor is also unchanged (sub-1 removed the earlier
`_chessAi` seam that `8073143` had introduced, restoring the 3-optional-arg signature; the
optional `notifier = null` default preserves pre-existing test construction sites).

### 2.4 Supporting Domain files

`git diff 96995d2 HEAD -- server/src/ChessMvp.Domain/Entities/Game.cs server/src/ChessMvp.Domain/Abstractions/`
is empty — the entity, the `OpponentMode` enum/property, and all abstraction interfaces are unchanged
by sub-1, so no hidden schema/contract shift could affect Human-mode behavior.

## 3. Test suite results

Command: `dotnet test tests/ChessMvp.Domain.Tests/ChessMvp.Domain.Tests.csproj --nologo -v q` (run from `server/`).

```
Passed!  - Failed: 0, Passed: 66, Skipped: 0, Total: 66, Duration: 4 s - ChessMvp.Domain.Tests.dll (net10.0)
```

**Result: 66 / 66 passed, 0 failed, 0 skipped — full green run.**

Files covered: `GameServiceTests.cs`, `DependencyIntegrationTests.cs`,
`GerasimleoChessRulesEngineAdapterTests.cs`, `HeuristicChessAiTests.cs`,
`HeuristicChessAiSelectionTests.cs` (5 test files).

- No compile errors; the suite builds and runs cleanly.
- **No human-mode regressions:** zero failures across the whole suite, covering every Human-path
  behavior — default `CreateGameAsync()` creation (Black empty / `WaitingForPlayer2`), the join flow
  (assign Black slot, flip to `Active`), slot-token resolution, and move submission for Human games.
- NuGet `NU1902`/`NU1903` warnings for `System.Security.Cryptography.Pkcs` 9.0.4 are known-advisory
  in this codebase and were ignored per established repository knowledge; they are not restore or
  build failures, and the test run completed successfully despite them.

## 4. Divergences found

**None on the Human path.** For completeness, the full set of sub-1 edits (all Computer-scoped):

1. `CreateGameAsync` signature widened with a defaulted `OpponentMode opponentMode = OpponentMode.Human`
   parameter (Human call sites unaffected).
2. New guarded Computer-only block in `CreateGameAsync` setting `OpponentMode`, `BlackSlotToken`,
   and `Status = Active` — unreachable for Human.
3. New Computer-only join guard prepended in `JoinGameAsync` — evaluates false for every Human game.
4. Comment text updates inside the Computer branch and guard (non-executable).
5. Removal of the earlier `IChessAi? _chessAi` constructor seam, restoring the pre-seam constructor
   signature (which itself matches the original Human-era 3-argument signature with optional notifier).

Items 1–5 all either short-circuit false for Human or are non-executable text, so the Human path's
observable behavior is identical to the pre-change committed version.

## 5. Acceptance criteria status

| Criterion | Status |
|---|---|
| Diff confirms Human path statements are identical to the pre-change committed version | ✅ Met — verified against `96995d2` (immediate pre-sub-1 parent); zero Human-path statement changes |
| Full domain test suite passes with no human-mode regressions | ✅ Met — 66/66 passed, 0 failed |
| Any divergence is documented in the subtask output | ✅ Met — no Human-path divergence; all Computer-scoped edits enumerated in §4 |

**No refactoring was performed** — this was a read-only verification; no production code was modified.
The only artifact added is this report.
