# PreconicAI API 2.0 (controllers)

The same API as `api/` — same routes, same answers, same database, same rules — written the HPM way:
**MVC controllers** with `[HttpGet]` / `[HttpPost]` methods instead of minimal-API lambdas, plus the
readability formatting (lines up to 120 characters, one statement and one property per line, braces always).
`api/` is not changed; both can run at the same time.

## What is where

| Folder | What | Was in `api/` |
|---|---|---|
| `Controllers/` | One controller per area. Each method is one endpoint: `[HttpPatch("trades/{id:long}")] public async Task<IActionResult> UpdateTrade(...)` | the `api.MapPatch(...)` lambdas in `Endpoints/*Endpoints.cs` |
| `Models/` | Request and response shapes (`TradePatch`, `BidDto`, `ProjectIn`, ...) | classes/records nested inside the `*Endpoints` classes |
| `Services/` | Shared queries and helpers used by controllers and other code (`TradeService.LoadTrades`, `ProjectService.Zones`, ...) | static helpers inside the `*Endpoints` classes |
| `Controllers/ApiControllerBase.cs` | `[ApiController]`, `[Route("api")]`, `Reply(...)`, and the 400 answer shape | — (new) |
| `Calc/ Infrastructure/ Import/ Export/ Live/ Proposal/ Docs/` | Unchanged logic (only formatting, and `XEndpoints.Y` references renamed to `XService.Y`) | same folders |

Controllers and their routes (186 endpoints in total, the same 184 as `api/` plus `/api/health` and `/api/health/live`,
which `api/` maps in `Program.cs`):

| Controller | Page / area | Endpoints |
|---|---|---|
| `AuthController` | sign-in, `/me`, lookups, partners | 6 |
| `AccountController` | sign-up, invitations, passwords, sessions | 8 |
| `AdminController` | company admin: users, partners, staff, templates, export, audit | 21 |
| `TemplatesController` | template library | 5 |
| `ProjectsController` | portfolio, project, versions, zones, markups, members, activity | 20 |
| `TradesController` | bid board, bids, buyout, budgets | 16 |
| `ScopeController` | scope match lines, answers, estimate, scratch pad | 10 |
| `ScopeExtrasController` | trade documents, qualifications, base requirements | 16 |
| `SummaryController` | price roll-up, fee carve-outs, indirect items | 6 |
| `TeamController` | crew plan, project overheads, precon costs | 21 |
| `PreconController` | precon services team and tasks | 8 |
| `PricingExtrasController` | alternates & VE, allowances, unit prices | 18 |
| `DocumentsController` | project documents, proposal reader | 7 |
| `PortalController` | bid portal (sub's private link) | 8 |
| `ImportController` | Excel import | 5 |
| `ExportsController` | all Excel/PDF exports | 1 |
| `AiController` | Ask Preconic proxy + AI views | 8 |
| `HealthController` | health checks | 2 |

Names changed only where two areas used the same name for a request shape (now `TeamMemberIn`, `PreconMemberIn`,
`ProjectMemberIn`, `AdminInviteIn`, `PortalInviteIn`, `TeamIdsIn`, `PreconIdsIn`, `PricingExtrasIdsIn`,
`SummaryIndirectIn`, `NewTradeIn`, `TradeBidIn`, `NewScopeLineIn`, `TemplateLineIn`) — JSON field names are unchanged.

## Run

Same database and settings as `api/`. If `src/Preconic.Api2/appsettings.Development.private.json` does not exist,
2.0 reads `api/src/Preconic.Api/appsettings.Development.private.json`, and it uses the first API's `data` folder for
uploaded files — so nothing to set up.

```
cd api-2.0
powershell -ExecutionPolicy Bypass -File Start-PreconicAI-API2.ps1            # http://localhost:5081/api/health
powershell -ExecutionPolicy Bypass -File Start-PreconicAI-API2.ps1 -Port 5080  # instead of the first API (stop it first)
dotnet test Preconic.Api2.slnx                                                 # the same 32 tests as api/
```

`/api/health` on 2.0 answers `"backend": "2.0 (controllers)"`, so you can see which one is running.
To use the web app with 2.0, run it on port 5080 (the Vite dev proxy points there), or build the web app — 2.0
serves `web/dist` like the first API.

Differences from `api/` in how it starts (not in what it answers):
- environment variables now win over `appsettings.*.private.json` (so `ConnectionStrings__PreconicAi` on a server
  always applies);
- the private-settings and `data` folder fallback to `api/` described above.

## How it was made and checked

The controllers were generated from `api/` with a Roslyn-based converter (each lambda body moved as-is into a
method; `HttpContext ctx` → the controller's `HttpContext`; `Db`, `IConfiguration`, ... → constructor injection;
`Results.Ok(x)` → `Ok(x)`), then formatted by a formatter that refuses any change other than whitespace, braces
around single statements, splitting long strings, and turning SQL strings into multi-line raw strings.

Then both APIs were run side by side on two copies of the same database and compared — see `COMPARISON.md`,
and `tests/compare/` to repeat it on your machine with one command.
