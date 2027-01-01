[← Back to main README](../README.md)

# Testing and CI

Two complementary layers of verification run on every push and pull request:
a unit test suite that proves the game is *correct*, and an HTTP smoke test
that proves the app *ships*. They catch different failure classes, and the
project has real examples of each (see [lessons learned](lessons-learned.md)).

Every past defect is mapped to whatever detects it today in the
[prevention matrix](lessons-learned.md#what-catches-each-of-these-now) -
including the handful that are still guarded only by a human following the
browser-verification procedure below.

## Unit and integration tests (`Sudoku.Tests`, 291 tests)

The suite spans three levels. Functional tests run over the real service graph
so they exercise the shipped wiring; unit tests for the coordinator substitute
deterministic stubs at the generator/solver interfaces (pure collaborators such
as the validator stay real) so behaviour is pinned on a fixed, hand-verifiable
fixture board; integration tests cover the composition root and the
protected-storage adapter over a real data-protection stack.

### Conventions

Every test follows the same shape, and CI enforces the build that runs them:

- **Naming** is `MethodUnderTest_ConditionOrInput_ExpectedBehavior`, so a
  failure name states the broken contract without opening the file.
- **Arrange / Act / Assert**, separated by blank lines.
- **No control flow in a test body.** Loops and conditionals live in named
  helpers (`TestBoards`, per-file scanners) or test doubles. Whole-board checks
  compare flattened arrays via `TestBoards.Values/Givens/Notes/Solution`:
  xUnit reports the first differing index, so the diagnostic is as good as a
  per-cell loop without the branching.
- **Exact assertions.** No `Assert.NotNull(result)` as a test's point; tests
  pin exact values, candidate bitmasks, `ParamName`s, and storage keys.
- **Time is injected** through `TestClock`, never read from the wall clock.

Coverage by area:

| Area | What is pinned |
|---|---|
| `Board` / `Cell` | Cloning fidelity (values, givens, notes, solution), the given-cell invariant, solution recording defends against bad input, note toggling rules |
| Board guardrails | Off-grid coordinates and digits outside 1..9 rejected with argument exceptions at the domain boundary (they previously surfaced as raw index faults or corrupted solver bitmasks) |
| `Position` | On/off-grid validity including extreme values, value equality, deconstruction |
| `BoardHistory` | Snapshot-stack semantics in isolation: undo/redo on empty trails, redo invalidation, snapshots are copies rather than references |
| `SudokuValidator` | Row, column and box constraints; the target cell is excluded from its own conflict check |
| `SudokuSolver` | Solves an empty board; rejects conflicting givens; a failed solve leaves the board untouched; the fast solution counter agrees with an independent naive counter |
| `SudokuGenerator` | Every generated board has exactly one solution (verified by the independent counter); the recorded solution agrees with the givens; clue counts by difficulty |
| `PuzzleGrader` | Band guarantees per difficulty; a Medium board never requires advanced techniques; grading is repeatable and does not mutate the board; contradictory positions grade as Advanced; constructor contract |
| Grading techniques | `GradingGrid` candidate bookkeeping (exact masks), naked and hidden singles, pointing and claiming locked candidates, naked pairs - each on a hand-built position where the deduction is verifiable on paper, plus no-progress cases |
| `SudokuService` | Given cells cannot be overwritten; ClearAll keeps clues; Solve succeeds despite wrong entries; conflicts detected |
| `SudokuService` (unit) | On the fixed fixture puzzle: mistake counting (exact counts, no solution means no mistakes), notes-mode branches, peer note sweep hits row/column/box only, no-op actions record no history, impossible digits and off-grid selections are ignored, solver-failure paths |
| Hints | Regression: hints survive wrong entries elsewhere; a hint corrects a wrong value in the selected cell |
| Undo / redo / notes | Atomic revert of compound actions (including swept pencil marks), redo invalidation, notes never count as placements |
| Mistakes | Wrong placements count, notes never do, undo does not forgive, snapshot round-trips the count |
| `GameSnapshot` | Full round-trip of values/givens/notes/solution; malformed snapshots rejected |
| `GameSession` | Restore-or-new startup, corrupt-save fallback, clock resume, persistence cadence, best-time rules (slower win keeps the record, auto-solve never records), solved games clear their save |
| `GameSession` edges | Reentrancy while generation is in flight (second request ignored), the clock neither runs during generation nor after a win, a tie never beats the record, negative persisted clocks clamp to zero |
| Puzzle allowance | Burst of 10 then one every 2 seconds on a hand-moved clock, both generation paths share it, idle time never saves up more than the burst, a refusal keeps the current game (or win) and says why, host settings reach the game, values that would remove the limit are rejected |
| Gameplay flows | Functional end-to-end: complete a game mistake-free; wrong entry corrected by a hint completes with the mistake on record; persist, restore in a fresh circuit and win - best time set, save cleared |
| Dependency injection | The composition root resolves the same graph `Program.cs` builds: correct implementations, scoped-vs-singleton lifetimes, all three grading techniques, container validates on build |
| Architecture | Dependency arrows point inward only, asserted over the compiled IL (NetArchTest): Domain references no sibling layer and no web or persistence library, Application never reaches Infrastructure or the host, Infrastructure never sees the host - with compiled assembly references pinned as the backstop for what the shared `Sudoku` namespace root keeps the prefix rules from banning |
| `GameStorage` | Adapter over real `ProtectedLocalStorage` + data protection (only the JS boundary is faked): full snapshot round-trip, payload is encrypted at rest, tampered or failing storage degrades to null instead of throwing, per-difficulty key scheme |
| `SecurityPostureTests` | Every finding from the security review, asserted against the real pipeline (see below) |
| `FrontendPostureTests` | Every finding from the frontend review that is checkable in source (see below) |

### Security regression tests

`SecurityPostureTests` boots the actual HTTP pipeline in-process with
`WebApplicationFactory<Program>` and asserts the hardening directly, so a
header or cookie policy dropped during a refactor fails `dotnet test` rather
than reaching production. Each test maps to a finding:

| Test | Prevents |
|---|---|
| `Responses_forbid_content_type_sniffing` | `nosniff` going missing |
| `Responses_carry_a_referrer_and_permissions_policy` | Referrer/Permissions policy removal |
| `Responses_are_protected_against_framing` | Clickjacking defences removal |
| `Content_security_policy_restricts_scripts_and_objects` | Regressing to a `frame-ancestors`-only policy |
| `Content_security_policy_never_allows_inline_scripts` | `'unsafe-inline'` creeping into `script-src` (it is required for `style-src`, so the temptation is real) |
| `Exactly_one_content_security_policy_header_is_sent` | The duplicate-header bug returning |
| `Antiforgery_cookie_is_secure_and_locked_down_in_production` | The `Secure` flag being dropped behind the proxy |
| `Antiforgery_cookie_policy_does_not_break_plain_http_development` | Someone "simplifying" the policy to `Always` everywhere, which throws on non-SSL requests |
| `Forwarded_headers_are_processed` | Losing the scheme/client-IP awareness the two above depend on |
| `RateLimit_CallerVariesTheForwardedForTheyWrote_StillRefusesPast240` | A second forwarded-headers pass letting callers pick their own rate-limit key, with the host switch on, off or absent |
| `ForwardedProto_AnyHostSwitch_TheProxysEntryDecidesTheScheme` | The same fix losing the HTTPS scheme, or trusting one the caller wrote |
| `RateLimit_Ipv6CallerVariesAddressInsideOneSlash64_IsCountedAsOneClient` | One IPv6 subscriber getting a fresh limit per address |
| `Unknown_host_headers_are_rejected` / `The_configured_host_is_still_served` | `AllowedHosts` regressing to `*`, **and** a too-narrow value taking the site down |
| `Not_found_responses_do_not_leak_diagnostics` | Stack traces or framework detail in error pages |

The paired host tests are deliberate: a security control that can only fail
open is half-tested. One asserts the attack is blocked, the other asserts
legitimate traffic still works.

### Frontend regression tests

`FrontendPostureTests` reads the shipped markup and CSS as text. It cannot
prove something *renders*, but it catches the exact defects the frontend
review found - each of which was invisible in a passing build:

| Test | Prevents |
|---|---|
| `Markup_contains_no_inline_event_handler_attributes` | An inline `onclick` the CSP blocks (this shipped, and silently broke the mobile menu). Blazor's `@onclick` is correctly ignored. |
| `Every_referenced_static_asset_exists` | A stylesheet or script reference with no file behind it - the Bootstrap link 404'd on every page load for months |
| `No_rule_makes_an_element_click_transparent_by_a_generic_class_name` | A bare single-class `pointer-events:none` rule disabling unrelated elements that share the name |
| `The_pencil_mark_overlay_does_not_share_a_class_with_the_notes_button` | The specific collision that made the Notes button unclickable |
| `No_source_file_contains_mojibake_from_a_bad_encoding_save` | A Windows-1252 save corrupting non-ASCII text (this happened to the About page). The bytes stay valid UTF-8 afterwards, so decoding cannot catch it - the test looks for the byte-pair signatures the corruption leaves behind. |

Contrast is *not* asserted in these tests: computing it correctly requires
compositing translucent layers as the browser renders them, which is a browser
job. It is measured during browser verification instead - see below.

Time is controlled through `TimeProvider` fakes and persistence through an
in-memory `IGameStore`, so the flow tests run in milliseconds.

```bash
dotnet test
```

## HTTP smoke test (`tools/smoke-test.ps1`, 23 checks)

This is a Blazor Server app - there is no REST/JSON API. The HTTP surface is
pages, static assets, and the SignalR negotiate endpoint, and the smoke test
exercises exactly that surface end to end, **including failure conditions**:

Happy paths:
- `GET /` returns the game page and wires up the Blazor client script
- `GET /about` returns the about page
- `app.css`, the scoped-CSS bundle, and the favicon are served with correct
  content types
- `POST /_blazor/negotiate` opens a circuit negotiation (the transport the
  whole game runs over)

Security headers (the review's findings, re-checked against whatever is
actually running - locally in CI, and against the live URL after deploy):
- `X-Content-Type-Options`, `Referrer-Policy`, `Permissions-Policy` and
  `X-Frame-Options` are present
- The CSP restricts scripts and is sent exactly once
- HSTS is set when the target is HTTPS
- The antiforgery cookie carries `Secure` over HTTPS
- An unknown `Host` header is refused

Failure conditions:
- Unknown routes (including a fake deep API path) return 404 with the
  not-found page - and never leak a raw exception page
- A missing static asset returns 404
- `GET` on the POST-only negotiate endpoint is rejected
- `POST` to a page route is rejected
- A malformed negotiate version never produces a 500

The script boots the app from its **built DLL** as a single process (so CI
can stop it cleanly on any OS), waits for readiness, runs the checks, and
exits non-zero on any failure. It is compatible with both Windows
PowerShell 5.1 and PowerShell 7+ - the differences between those editions
bit twice during development; see [lessons learned](lessons/operations.md).

```bash
# self-contained: build, start, test, stop
./tools/smoke-test.ps1 -StartServer

# against an already-running instance
./tools/smoke-test.ps1 -BaseUrl http://localhost:5260
```

### Why a smoke test when there is no API?

Because it tests the layer no unit test can see: hosting. The project's
worst historical bug was a total outage - every page dead with a
`FileNotFoundException` on the static-asset bundle - while the entire unit
suite stayed green, since unit tests never boot the host. The smoke test
runs the built app and fetches those exact files, so that whole class of
configuration regression now fails a build in seconds.

## Browser verification

Rendering, layout and interaction claims cannot be seen by a unit test or by
the smoke test, so they are settled in a real browser. The method below is
not ceremony - every rule on it exists because skipping it produced a wrong
answer at least once ([lessons learned](lessons/frontend.md)).

- **Drive real input.** Clicks resolved through the compositor, never
  `element.click()` or a constructed event. Dispatched events skip hit
  testing entirely, which is exactly where `pointer-events:none`, overlays
  and z-order bugs live.
- **Wait for the round-trip.** Blazor Server turns every interaction into a
  WebSocket round-trip. An assertion made in the same breath as the click
  reads the *previous* DOM and will call a working feature broken.
- **Measure, do not eyeball.** Geometry is answered with
  `getBoundingClientRect()` and `scrollWidth` against `clientWidth`, not by
  reading pixels off a screenshot - screenshots are scaled by
  `devicePixelRatio`, and the element may not even be in view.
- **Prove the fix in the live page first.** Setting the candidate property on
  the running DOM and re-measuring turns "this should fix it" into a
  measurement before a single line is edited.
- **Confirm the input landed.** When an interaction appears to do nothing, a
  temporary listener reporting `isTrusted` and the event offsets separates
  "the app is broken" from "the harness missed the target".
- **Listen for `securitypolicyviolation`.** A CSP blocks things without
  throwing, so a clean-looking console is not a clean policy. Arming that
  listener is what exposed the inline handler the policy was silently killing.
- **Composite backgrounds before judging contrast.** `getComputedStyle` returns
  the declared `rgba(...)`, not the rendered pixel; comparing text against an
  unblended translucent layer produces confidently wrong ratios. Walk the
  ancestor chain, alpha-composite each layer, and skip `disabled` controls
  (WCAG exempts them).

Contrast is re-measured across every difficulty state and with the colour panel
open, because the active-pill styling differs per difficulty and only the
selected one is filled.

What that looks like in practice for this app: load the HTTP profile and
confirm a puzzle generates and the clock advances (proof the circuit is
live), click a cell and place a digit, toggle Notes, navigate away and back
to confirm the saved game restores, and read the console for exceptions.

## The pipeline (`.github/workflows/ci.yml`)

Two independent jobs on every push and PR to `main`:

```mermaid
flowchart LR
    Push["push / pull request"] --> A["build-and-test<br/>restore, Release build,<br/>291 tests"]
    Push --> B["smoke-test<br/>pwsh tools/smoke-test.ps1 -StartServer<br/>boots the built DLL, 14 HTTP checks"]
```

CodeQL also runs on every push and pull request, but it is **not** a workflow
in this repository — it is GitHub's *default setup*, configured in the repo's
Code security settings, and it covers C#, Actions, JavaScript and Python.
Do not add a `codeql.yml`: an advanced-configuration workflow cannot upload
its results while default setup is enabled, so the job fails with
"CodeQL analyses from advanced configurations cannot be processed when the
default setup is enabled" even though the scan itself succeeded.

Pipeline hygiene:
- `permissions: contents: read` - the workflow token carries least privilege
- The SDK is pinned by feature-band floor in `global.json` so local and CI
  builds resolve compatibly
- `TreatWarningsAsErrors` is on solution-wide (`Directory.Build.props`);
  the build is warning-free and stays that way

See also: [lessons learned](lessons-learned.md) · [tech stack](tech-stack.md)

[← Back to main README](../README.md)
