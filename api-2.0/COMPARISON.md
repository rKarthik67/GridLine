# First API (`api/`) vs API 2.0 (`api-2.0/`)

Run on 21 Dec 2026 in a test copy of the database (schema 18), both APIs side by side, each on its own copy.

## Result

| Check | First API | API 2.0 |
|---|---|---|
| Routes | 184 + 2 health | the same 184 + 2 health, same paths, verbs and route constraints |
| Same-call comparison (`tests/compare/suite.py`) | — | **277 of 278 calls identical** (status, content type, JSON); 1 known difference below |
| Routes covered by the suite | — | 184 of 184; 182 with a successful call (the other 2 are below) |
| Database after the suite (`dbdiff.py`, 27,673 rows) | — | **identical** (after masking timestamps, password salts, token hashes, timings) |
| Excel exports, cell by cell | — | identical (PDF sizes within 2%) |
| Unit tests (calc vectors, AI auth, import template) | 32 passed | 32 passed |
| `api/tests/smoke.mjs` (sign-up, isolation, invites, lockout, admin) | all passed | all passed |
| Web app, 19 pages opened in a browser (`ui_check.mjs`) | — | same API calls, no failed calls, same page text |
| Live updates (SignalR) | works | works (same hub, unchanged) |
| Speed (median, 25 runs): projects / bid board / scope / roll-up / crew | 4.0 / 10.6 / 7.6 / 13.4 / 5.5 ms | 4.8 / 11.1 / 7.7 / 12.9 / 5.2 ms (same within noise) |

AI chat was compared with the real AI service code and a scripted model (chat stream, history list/open/rename/
delete, feedback): identical.

## Known difference (on purpose)

`PATCH`/`POST`/`PUT` sent **without a JSON body and without a Content-Type**: the first API answers 404
"No such API endpoint." (minimal APIs don't match the route), 2.0 answers 415 Unsupported Media Type. The web app
always sends a JSON body, so users never see this; 415 is the correct answer.

## Bugs found in both APIs (not fixed — 2.0 keeps the same behaviour)

1. **Copy project fails** — `POST /projects/{id}/copy` answers 409 "That would create a duplicate (versiontask_pkey)".
   `CreateProject` already adds the company's default precon tasks to the new version, then
   `Versions.CopyContent` inserts the source version's tasks again. Fix: `ON CONFLICT DO NOTHING` on that insert in
   `Versions.CopyContent` (or skip the default tasks when copying).
2. **Adding a trade partner without `diverseTags`** — `POST /admin/partners` answers 500 (`text[]` column gets a null
   `text`). The web app always sends `diverseTags: []`, so only other API callers hit it. Fix: `@DiverseTags::text[]`.
3. **Sign-out takes up to 30 seconds** for the token that signed out (sign-ins are cached for 30 s). Fix: bump the
   user's session stamp on logout, as "sign out other sessions" already does.

Say the word and I'll fix these in both, or only in 2.0.

## Code shape

| | First API | API 2.0 |
|---|---|---|
| Endpoint code | 17 `*Endpoints.cs` files, 4,942 lines | 19 controllers (6,621 lines) + 16 model files (724) + 17 service files (3,090) |
| Lines over 120 characters (whole API) | 1,816 (longest 433) | 185 (mostly SQL inside raw strings) |
| One endpoint | a lambda inside `Map(...)` | a method with `[HttpPatch("trades/{id:long}")]` |
| Services (Db, config, ...) | lambda parameters | constructor (primary constructor) |
| Request shapes | nested in the endpoints class | `Models/`, top-level |
| Shared queries | static methods in the endpoints class | `Services/` |
| `if (x) y;` | one line | braces, own lines |
| SQL | long single-line strings | multi-line raw strings, a clause per line |

The total line count roughly doubles — that is the formatting (one item per line), not new code.

### The same endpoint, before and after

First API (`Endpoints/TradeEndpoints.cs`):

```csharp
api.MapPut("/trades/{id:long}/pick", async (long id, CarryIn body, HttpContext ctx) =>
{
    await using var w = await Work.Begin(ctx);
    w.User.Require("trade.pick");
    var s = await Access.Trade(w, id);
    if (body.BidId is long bid)
    {
        var ok = await w.One<string>("SELECT State::text FROM Bid WHERE BidId = @bid AND TradeId = @id AND ArchivedAt IS NULL", new { bid, id })
                 ?? throw ApiException.Bad("That bid is not on this trade.");
        if (ok is "disqualified" or "declined") throw ApiException.Bad("A disqualified or declined bid can't be picked.");
    }
    ...
    return Results.Ok(await Reply(w, id, sum));
});
```

API 2.0 (`Controllers/TradesController.cs`):

```csharp
[HttpPut("trades/{id:long}/pick")]
public async Task<IActionResult> PickBid(long id, [FromBody] CarryIn body)
{
    await using var w = await Work.Begin(HttpContext);
    w.User.Require("trade.pick");
    var s = await Access.Trade(w, id);
    if (body.BidId is long bid)
    {
        var ok = await w.One<string>("""
            SELECT State::text
            FROM Bid
            WHERE BidId = @bid AND TradeId = @id AND ArchivedAt IS NULL
            """, new { bid, id })
                 ?? throw ApiException.Bad("That bid is not on this trade.");
        if (ok is "disqualified" or "declined")
        {
            throw ApiException.Bad("A disqualified or declined bid can't be picked.");
        }
    }
    ...
    return Ok(await TradeService.Reply(w, id, sum));
}
```

## Switching later

When you're happy with 2.0: run it on 5080 (`Start-PreconicAI-API2.ps1 -Port 5080`) and use the app as usual for a
while. To make it the API for good, the deploy files (`docker-compose.yml`, the VM guide) point at
`api-2.0/src/Preconic.Api2` instead of `api/src/Preconic.Api` — I'd do that as a separate step.
