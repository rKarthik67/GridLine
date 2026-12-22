# Tools used to make API 2.0

Both tools use the C# compiler (Roslyn) that ships with the .NET SDK — no extra packages.

## Converter — `api/` minimal APIs → controllers, models, services

```
dotnet build ..\api\src\Preconic.Api\Preconic.Api.csproj
dotnet run --project tools\Converter -- ..\api\src\Preconic.Api C:\temp\api2-out
```

It compiles `api/` in memory (it stops if `api/` doesn't compile), then for every `XEndpoints` class writes:
- `Controllers/<Area>Controller.cs` — each `api.MapVerb("/route", lambda)` becomes a `[HttpVerb("route")]` method whose
  body is the lambda's body; `HttpContext ctx` → `HttpContext`; services (`Db`, `IConfiguration`, ...) → constructor;
  `Results.Ok(x)` → `Ok(x)`, plain return values → `Ok(value)`; `.AllowAnonymous()` → `[AllowAnonymous]`;
  `.RequireRateLimiting(p)` → `[EnableRateLimiting(p)]`. Method names come from the route, or from `names.txt`.
- `Models/<Area>Models.cs` — the nested request/response classes, as top-level types (renamed when two areas share a name)
- `Services/<Area>Service.cs` — everything else in the class (queries, helpers, constants)
- copies of all other files with `XEndpoints.Member` references pointed at the new places, and `routes.tsv`.

## Formatter — readability formatting

```
dotnet run --project tools\Formatter -- src\Preconic.Api2            # a folder or single files
```

One member per line, one statement per line, `{ }` around every `if`/`foreach`/`for`/`while` body, `else` on its own
line, SQL strings longer than a line turned into multi-line raw strings (`"""`) broken at FROM / WHERE / JOIN ...,
and lines over 120 characters wrapped (arguments, anonymous objects, `? :`, `&&`, `||`, `??`, long strings and
comments). After formatting a file it checks that the file still parses and that nothing changed except whitespace,
braces, trailing commas and string splitting — otherwise it leaves the file as it was.
About 185 lines stay longer than 120 characters: mostly SQL inside existing raw strings that has no safe break point.

## If `api/` changes before you switch to 2.0

Re-run the converter into an empty folder, run the formatter on it, then copy `Controllers/` (keeping
`ApiControllerBase.cs` and `HealthController.cs`), `Models/`, `Services/` and the other folders over
`src/Preconic.Api2`. `Program.cs` and `Preconic.Api2.csproj` are hand-written — compare them with `api/` by eye.
Then run `tests/compare` again.
