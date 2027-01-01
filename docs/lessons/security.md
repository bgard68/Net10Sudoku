[← Lessons index](../lessons-learned.md) · [← Main README](../../README.md)

# Lessons: security

Findings from the DevOps security review, plus the two defects the review itself introduced while fixing them, and a later review of the [abuse limits](#abuse-limit-review-2026-12-31).

## Security hardening

These came out of a DevOps security review of the pipeline, the cloud posture
and the runtime. Two of them are bugs the review *introduced* while fixing
something else, which is the more useful half of the story.

### The reverse proxy that silently unsecured a cookie
**Bug:** The antiforgery token cookie was served without the `Secure`
attribute. Probing production showed `httponly` and `samesite=strict` present,
`secure` absent - while Azure's own affinity cookie in the same response had
it, which is what made the omission obvious rather than theoretical.

**Root cause:** App Service terminates TLS and forwards to Kestrel over plain
HTTP. The app never called `UseForwardedHeaders`, so `Request.IsHttps` was
`false` inside the process, and the default `SameAsRequest` cookie policy
faithfully declined to mark the cookie secure. Nothing was misconfigured in the
cookie code; the app simply could not see that it was serving HTTPS. The same
blindness would have made any IP-partitioned rate limiting meaningless, since
every client would have looked like the proxy.

**Fix:** Process `X-Forwarded-Proto` and `X-Forwarded-For`, and set the cookie
policy to `Always` outside Development.

**Lesson:** Behind a TLS-terminating proxy, "is this request secure?" is not a
question the app can answer on its own. Configure forwarded headers *first*;
several unrelated-looking defects downstream are really this one.

### The Secure-cookie fix that broke every POST
**Bug (self-inflicted, caught before it shipped):** Setting
`options.Cookie.SecurePolicy = CookieSecurePolicy.Always` unconditionally
turned every POST into a **500**.

**How it was found:** The smoke test's existing "POST to a page route is
rejected (405 or 404)" check went red immediately after the change - it had
been green on the previous run, so the change was the suspect. Nothing about a
cookie policy suggests a POST failure, so guessing would have been slow.

**How it was diagnosed:** Rather than reason about it, the app was started with
its console redirected to a log, a single `curl -X POST` fired at a page route,
and the log read. The exception named itself exactly:

```
System.InvalidOperationException: The antiforgery system has the configuration
value AntiforgeryOptions.Cookie.SecurePolicy = Always, but the current request
is not an SSL request.
   at Microsoft.AspNetCore.Antiforgery.DefaultAntiforgery.CheckSSLConfig(HttpContext)
```

**Root cause:** ASP.NET Core does not merely skip the `Secure` attribute when
the policy cannot be honoured - it throws. So `Always` is safe only where every
request genuinely is SSL. Locally (plain `http://localhost`) it is not.

**Why this mattered more than a dev-only annoyance:** production reaches
`IsHttps == true` *only because* forwarded headers are configured. Had that
configuration been wrong or removed, the same exception would have fired on the
live site instead of a local one - a hardening change turning into an outage.

**Fix:** `Always` outside Development, `SameAsRequest` inside it. Both halves
are now pinned by tests, so neither can be "simplified" away.

**Lesson:** A security setting that throws when it cannot be satisfied is a
liveness risk, not just a correctness one. Verify hardening in an environment
that actually resembles production, and read the exception instead of inferring
it - the framework named the property, the value and the reason in one line.

### An API error is not evidence a feature is off
**Bug (in the review, not the code):** The security review reported that GitHub
secret scanning and push protection were not enabled, and recommended turning
them on. Both were already on. The claim came from the secret-scanning REST
endpoint returning *"Repository does not have GitHub Advanced Security
enabled"* - which is a statement about the paid GHAS **API surface** on a free
public repository, not about whether scanning is running. Opening
*Settings → Advanced Security* showed Secret Protection, push protection and
CodeQL all active.

**Fix:** Verify platform settings in the settings UI, and record the actual
state in `security.md` rather than an inference.

**Lesson:** A failed API call answers "can I query this?", not "is this
configured?". When a security control is reported missing, confirm it in the
place that owns the setting before writing it down - a false negative in a
security report wastes attention and erodes trust in the rest of the findings.

### One header, sent twice
**Bug:** After adding a Content-Security-Policy, responses carried **two** CSP
headers: the new policy, and a bare `frame-ancestors 'self'` the framework
appends while rendering. Browsers intersect duplicate policies, so the effective
result was correct - by luck.

**Fix:** Write the headers from a `Response.OnStarting` callback so they land
last and overwrite, plus a test asserting exactly one header is sent.

**Lesson:** "It works in the browser" is not the same as "it is what I
declared". Middleware ordering decides who writes last, and a response header
set too early is a suggestion rather than a decision.

## Abuse-limit review, 2026-12-31

**Who checked:** AI review agents working separately - a red team / application
security agent (source review) and a DevSecOps agent (hosting, alerts, packages
and source) - plus a rules reviewer on the finished change. The lead reviewer
reproduced the attack before anything was changed.

**How:** everything ran locally on a developer PC: the attack and the CPU
measurements in Release, the checks of the finished fix in Debug. No traffic
went to the live site, and nothing was measured on Azure. The limits as they
stand now are described in [security posture](../security.md#runtime-hardening).

### The rate limit a caller could opt out of
**Bug:** A caller could get a fresh rate limit on every request by inventing an
address, if the host had `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`.

**How it was attacked:** Each request carried a different made-up left-hand
`X-Forwarded-For` entry with the same real address last. With the switch on, 260
of 260 requests were served against a limit of 240. With it off the limit held.

**How it was found:** The red team agent suspected it from the source; the lead
reviewer confirmed it by running it.

**Root cause:** The switch makes the framework add its own forwarded-headers
pass, and the app added another. Each pass takes the rightmost remaining entry.
The first took the proxy's, the second took the one the caller wrote, and the
limiter used that as the client's identity.

**Fix:** The app leaves out its own pass when the switch is on, so there is
always exactly one. IPv6 callers are now counted by /64, because rotating
through the addresses of one network had the same effect as inventing them.

**Proof:** These `SecurityPostureTests` run the real pipeline, and each fails
when its part of the fix is undone:
`RateLimit_CallerVariesTheForwardedForTheyWrote_StillRefusesPast240`,
`ForwardedProto_AnyHostSwitch_TheProxysEntryDecidesTheScheme` and
`RateLimit_Ipv6CallerVariesAddressInsideOneSlash64_IsCountedAsOneClient`.

**Lesson:** The options were right; the number of passes was not, and an options
check cannot see that. Test a limit by attacking it through the whole pipeline,
under every host setting that can change the pipeline.

### The work that never passed the limiter
**Bug:** One connected player could generate puzzles without limit. The HTTP
limiter counts requests, and new puzzles are asked for over the open circuit.

**How it was found:** The red team and DevSecOps agents each raised it
independently from the source. The cost was then measured over 100 puzzles per
level, as average CPU time:

| Level | Average CPU |
|---|---|
| Easy | 0.3 ms |
| Medium | 6.9 ms (slowest 31 ms) |
| Hard | 1.4 ms |
| Professional | 1.9 ms |

These are averages from a separate run, so they differ from the medians in [puzzle generation](../puzzle-generation.md). That is modest for one puzzle, but there was no limit on how many, and the Free
tier has a daily CPU quota.

**Fix:** A [per-circuit puzzle allowance](../security.md#runtime-hardening),
spent in `SudokuService`, which both ways of generating go through. A refused
player sees a short message and keeps the current game.

**Proof:** `PuzzleAllowanceTests`, chiefly
`NewAsync_BurstSpent_RefusesWithoutGenerating`,
`New_BurstSpentThroughNewAsync_SharesTheSameAllowance` and
`StartNewAsync_Refused_SaysSoAndLeavesTheCurrentGameIntact`. Undoing parts of
the fix also exposed a weak test: the idle-time one first passed without the cap
it was meant to prove, and was corrected.

**Lesson:** In Blazor Server the HTTP pipeline guards the front door only.
Anything costly that a circuit can trigger needs its own limit, in the layer
that does the work rather than on the button.

### The exemption that never happens
**Bug (in the comment and docs, not the behaviour):** `Program.cs` and the docs
said a circuit's WebSocket was exempt from the rate limiter. It is not.

**How it was found:** A client that had spent its limit asked a local server for
a WebSocket upgrade and got 429; a fresh client got 101. The likely reason is
that `IsWebSocketRequest` is read before the WebSocket middleware has run; that
part is reasoned, not traced.

**Fix:** The comment and the docs now say what happens. The branch itself is
still there, as an open decision below.

**Lesson:** A comment about what a limiter skips is a claim. Send the request
and see.

### What remains

- **Many circuits at once.** Each gets its own allowance and nothing caps the
  total. Only the HTTP limit on opening circuits slows this down.
- **The unused WebSocket exemption.** Removing it changes nothing today. Making
  it work would remove that brake on opening circuits. The cost of the present
  behaviour is that a player over the limit cannot reconnect until the window
  resets. Owner's decision.
- **The live host's switch.** It is not among the app settings, but the host
  image may set it itself; this was not confirmed. The fix holds either way.
- **CodeQL** had not run on this change when this was written.


[← Lessons index](../lessons-learned.md) · [← Main README](../../README.md)
