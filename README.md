# Flake Ledger

An internal developer tool that answers one question: **which CI tests fail for reasons that are not the code?**

CI jobs upload their JUnit XML report. The API keeps every result per commit, labels each test as
**Broken**, **Flaky**, **Suspect**, **Not enough data** or **Stable**, groups failure messages into
signatures, and keeps a quarantine list that CI can read as a plain-text skiplist. An Angular UI
shows the ledger, a per-commit history strip for each test, and the quarantine workflow.

- **API:** C# / ASP.NET Core minimal API on .NET 11, EF Core + SQLite, xUnit
- **Web:** Angular 21 (standalone components, signals, zoneless), Vitest unit tests
- **End-to-end:** Playwright against the real API + Angular dev server, desktop and Pixel 7, axe WCAG 2.2 AA in light and dark

![Detail view: flaky test with history grouped by commit](docs/detail-desktop.png)

> Screenshots and the local dev database use a **synthetic** demo dataset generated from a fixed
> random seed (`DemoSeed.cs`). None of it is real CI history.

## How it decides

| Verdict | Rule (over the last 30 non-skipped results on the branch) |
|---|---|
| **Broken** | Failed the last 3 runs in a row. Checked first: a test failing every time needs a fix, not a quarantine. |
| **Flaky** | The **same commit** both passed and failed (e.g. a CI retry), or a run passed only after an in-job rerun (Surefire `<flakyFailure>`). Same code, different result: the strongest evidence there is. |
| **Suspect** | No same-commit evidence, but the outcome flips between consecutive runs at least 20% of the time. |
| **Not enough data** | Fewer than 5 results and no same-commit evidence. |
| **Stable** | Everything else, including a test that had a real regression and was fixed (two flips over many runs). |

Thresholds live in `ClassifierOptions`. Skipped results are ignored. Results are ordered by a
server-assigned run sequence, not by CI timestamps, so clock skew between runners does not reorder history.

## Design decisions

- **Same-commit flips over flip rate.** Flip rate alone cannot tell a flaky test from a regression
  followed by a fix; both flip. Two different results for one commit can only come from something
  outside the code (timing, ordering, shared state, infrastructure). That is why "Flaky" needs it and
  a high flip rate without it is only "Suspect".
- **Idempotent ingest.** A report is keyed by `(runId, attempt)` with a unique index. Re-uploading the
  same attempt returns `200` with the original summary; the same `runId` with a different commit is a
  `409`. A concurrent duplicate that loses the race on the unique index is turned into the same `200`.
  A new `attempt` of the same run is a new result, which is what makes retries useful evidence.
- **Safe XML.** The parser streams with `XmlReader`, refuses any DTD (`DtdProcessing.Prohibit`, no resolver),
  caps upload size at 5 MB and failure messages at 500 characters.
- **JUnit dialects.** `<testsuites>` or bare `<testsuite>` roots, nested suites, `classname` falling back to
  the suite name, `<failure>`/`<error>`/`<skipped>`, and Maven Surefire's `<flakyFailure>`/`<rerunFailure>`.
  A test id that appears twice in one report is merged; mixed results inside one report count as in-run flakiness.
- **Failure signatures.** The first line of the message with GUIDs, timestamps, hex and numbers replaced, so
  `Timeout after 5023ms` and `Timeout after 4981ms` group together.
- **Quarantine with an exit.** Quarantining records the latest run sequence. Release is suggested after 10
  clean passes in a row after that point (a pass that needed a retry does not count, a failure resets it).
  `GET /api/quarantine/skiplist` returns one id per line for a CI step to read.
- **Angular structure.** Pure helpers (`format.ts`) hold filtering, grouping and validation, so the
  components stay thin and the logic is unit-tested without a DOM. State is plain signals; a late
  detail response for a test the user already left is dropped.
- **Errors as ProblemDetails.** Validation errors return `errors` per field; the UI shows `detail`.

## API

| Method | Path | Notes |
|---|---|---|
| `POST` | `/api/runs?runId=&attempt=&commit=&branch=` | Body: JUnit XML (`application/xml`). `201` new, `200` duplicate, `400`, `409`, `413`, `415`. |
| `GET` | `/api/tests?branch=main&verdict=flaky&q=cart` | Summaries, most severe first. |
| `GET` | `/api/test?id=…&branch=main` | Summary, last 50 results, failure signatures, quarantine. |
| `GET` | `/api/branches` | |
| `GET`/`POST`/`DELETE` | `/api/quarantine` | `POST {testId, reason, owner}`; `DELETE ?id=`. |
| `GET` | `/api/quarantine/skiplist` | `text/plain`, one test id per line. |

Uploading from CI:

```bash
curl -X POST "$LEDGER_URL/api/runs?runId=$GITHUB_RUN_ID&attempt=$GITHUB_RUN_ATTEMPT&commit=$GITHUB_SHA&branch=$GITHUB_REF_NAME" \
  -H 'Content-Type: application/xml' --data-binary @junit.xml
```

## Run it

```bash
# API on http://localhost:5269 (Development seeds the synthetic demo data into flake-ledger.dev.db)
cd api/FlakeLedger.Api && dotnet run --launch-profile http

# Web on http://localhost:5202, proxies /api to the API
cd web && npm ci && npm start
```

## How it was tested

- **63 xUnit tests** (`dotnet test`): the JUnit parser (dialects, merging, malformed input, DOCTYPE/XXE),
  the classifier (every verdict, thresholds, window, ordering, case-insensitive commits, release check),
  fingerprints, and the HTTP API through `WebApplicationFactory` on a fresh in-memory SQLite database per test
  (idempotency, conflicts, validation, 413/415, branch isolation, quarantine lifecycle). One test runs the
  synthetic seed through the real ingest path and checks the verdicts it produces.
- **24 Vitest tests** (`npm test` in `web/`): helpers plus the root component with `HttpTestingController`
  (filters, search, empty and error states, retry, detail, form validation, quarantine and release,
  branch switch, stale response).
- **16 Playwright runs** (`npm run e2e`): 8 specs × desktop Chrome and Pixel 7 against the real API and
  Angular dev server, including an axe WCAG 2.2 AA scan in light and dark mode and a no-horizontal-scroll check.
- **Mutation check:** 7 deliberate bugs were introduced one at a time (off-by-one in the broken streak,
  `Ignore` instead of `Prohibit` for DTDs, `||` for `&&` in same-commit detection in C# and TypeScript,
  a release streak that never resets, removing the stale-response guard, removing the up-front duplicate
  lookup). 6 were caught. The DTD one first survived (the old test only used a defined entity), so a
  "any DOCTYPE is rejected" test was added. The duplicate-lookup removal is equivalent: the unique index
  and the race handler still return the same `200`.
- CI (`.github/workflows/ci.yml`) runs the API build with warnings as errors and tests, web tests and
  build on Node 22 and 24, then the Playwright suite.

## Honest limits

- **Not run against a real CI system.** All data seen in the UI and screenshots is synthetic.
- **No auth.** Anyone who can reach the API can upload or quarantine. A real deployment needs an upload token
  per pipeline and SSO for the UI.
- **Computed on read.** `/api/tests` loads every result for the branch and classifies in memory. That is fine
  for thousands of runs, not for years of history; a real version would keep a rolling per-test summary.
- **SQLite + `EnsureCreated`.** No migrations and no Postgres provider wired up yet.
- **Thresholds are guesses** (30-run window, 3-failure streak, 20% flip rate, 10 passes to release), not tuned
  on real data.
- **Angular 21, not 22.** Angular 22 needs Node ≥ 24.15; the machine this was built on had 24.13.
- Never tested with a real screen reader; accessibility checks are axe-only.
