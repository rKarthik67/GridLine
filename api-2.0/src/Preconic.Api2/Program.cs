using System.Text.Json.Serialization;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Preconic.Controllers;
using Preconic.Docs;
using Preconic.Infrastructure;
using Preconic.Live;
using Preconic.Proposal;

// PreconicAI API 2.0 — the same endpoints, database and rules as src/Preconic.Api,
// written as MVC controllers (Controllers/), request/response shapes (Models/) and shared queries (Services/).

var builder = WebApplication.CreateBuilder(args);
var env = builder.Environment.EnvironmentName;
builder.Configuration.AddJsonFile($"appsettings.{env}.private.json", optional: true, reloadOnChange: true);

// Side by side with the first API: when this copy has no private settings of its own,
// use the first API's (api/src/Preconic.Api/appsettings.<env>.private.json) so both talk to the same database.
var firstApi = Path.GetFullPath(Path.Combine(
    builder.Environment.ContentRootPath, "..", "..", "..", "api", "src", "Preconic.Api"));
var ownPrivate = Path.Combine(builder.Environment.ContentRootPath, $"appsettings.{env}.private.json");
var firstPrivate = Path.Combine(firstApi, $"appsettings.{env}.private.json");
if (!File.Exists(ownPrivate) && File.Exists(firstPrivate))
{
    builder.Configuration.AddJsonFile(firstPrivate, optional: true, reloadOnChange: true);
}
// Environment variables win over the settings files (hosting: ConnectionStrings__PreconicAi, Storage__Root, ...).
builder.Configuration.AddEnvironmentVariables();
// Uploaded files: share the first API's data folder unless Storage:Root says otherwise.
if (string.IsNullOrEmpty(builder.Configuration["Storage:Root"]) && Directory.Exists(Path.Combine(firstApi, "data")))
{
    builder.Configuration["Storage:Root"] = Path.Combine(firstApi, "data");
}

var cs = builder.Configuration.GetConnectionString("PreconicAi")
         ?? throw new InvalidOperationException(
             "Set ConnectionStrings:PreconicAi (appsettings.Development.private.json, "
             + "or the ConnectionStrings__PreconicAi environment variable when hosted).");

Db.Init();
QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
builder.Services.AddSingleton(Db.Build(cs));
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<Storage>();
builder.Services.AddSingleton<PresenceTracker>();
builder.Services.AddSingleton<ProposalQueue>();
builder.Services.AddSingleton<IEmailSender, EmailSender>();
builder.Services.AddHostedService<PresenceSweeper>();
builder.Services.AddHostedService<ProposalReader>();
builder.Services.AddHttpClient();
builder.Services.AddMemoryCache();
builder.Services.AddProblemDetails();
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
builder.Services.AddPreconicSecurity(builder.Configuration);

// Controllers. The options keep every answer identical to the first API:
// - JSON: web defaults (camelCase), nulls written out
// - a null result is sent as "null" with 200 (not 204)
// - 404/400 results are not rewritten into ProblemDetails; errors use the shape from Infrastructure/Errors.cs
// - non-nullable strings in request bodies are not treated as [Required]
builder.Services
    .AddControllers(o =>
    {
        o.OutputFormatters.RemoveType<HttpNoContentOutputFormatter>();
        o.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
    })
    .AddJsonOptions(o => o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never)
    .ConfigureApiBehaviorOptions(o =>
    {
        o.SuppressMapClientErrors = true;
        o.InvalidModelStateResponseFactory = ApiControllerBase.InvalidModelState;
    });

var swagger = Swagger.Enabled(builder);
if (swagger)
{
    Swagger.AddServices(builder);
}
builder.Services
    .AddAuthentication(TokenAuthHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, TokenAuthHandler>(TokenAuthHandler.SchemeName, null);
builder.Services.AddAuthorization(
    o => o.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build());
builder.Services
    .AddSignalR()
    .AddJsonProtocol(o =>
        o.PayloadSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 200L * 1024 * 1024);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 200L * 1024 * 1024);

var app = builder.Build();
app.Logger.LogInformation("PreconicAI API 2.0 (controllers) starting");

// --migrate (or Db:AutoMigrate=true): bring the database up to the latest db/migrations file,
// then carry on (or exit with --migrate-only)
var migrateOnly = args.Contains("--migrate-only");
if (migrateOnly || args.Contains("--migrate") || app.Configuration.GetValue<bool>("Db:AutoMigrate"))
{
    var folder = Migrator.Folder(app.Configuration, app.Environment);
    var source = app.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
    var applied = await Migrator.Run(source, folder, app.Logger);
    if (applied.Count > 0)
    {
        app.Logger.LogInformation("Applied migrations {List} from {Folder}", string.Join(", ", applied), folder);
    }
    if (migrateOnly)
    {
        return;
    }
}

app.UsePreconicSecurity();
app.UseResponseCompression();
app.UseRequestLog();
app.UseApiErrors();

// Static web app (web/dist) when it has been built — one address for the API and the pages.
var dist = builder.Configuration["Web:Dist"] is { Length: > 0 } d
    ? d
    : Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "..", "web", "dist"));
var serveWeb = Directory.Exists(dist);
if (serveWeb)
{
    var files = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dist);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = files,
        OnPrepareResponse = r =>
        {
            // hashed assets can be cached for a year; index.html must always be re-checked
            var cache = r.Context.Request.Path.StartsWithSegments("/assets")
                ? "public,max-age=31536000,immutable"
                : "no-cache";
            r.Context.Response.Headers.CacheControl = cache;
        },
    });
}
app.UseAuthentication();
app.UseAuthorization();

// Every endpoint is a controller action under Controllers/ (route prefix /api from ApiControllerBase).
app.MapControllers();
app.MapGroup("/api")
    .MapFallback(() => Results.Problem(statusCode: 404, title: "No such API endpoint."))
    .AllowAnonymous();
app.MapHub<ProjectHub>("/hubs/project");
if (swagger)
{
    Swagger.Map(app);
}
if (serveWeb)
{
    var webFiles = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dist);
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = webFiles }).AllowAnonymous();
}

// Local dev sign-in only: give seeded users a password the first time. Never in Staging or Production.
if (app.Environment.IsDevelopment() && builder.Configuration["Seed:DevPassword"] is { Length: > 0 } devPw)
{
    try
    {
        await using var c = await app.Services.GetRequiredService<Db>().Open();
        var ids = (await c.QueryAsync<long>("SELECT UserId FROM AppUser WHERE PasswordHash IS NULL")).ToList();
        foreach (var id in ids)
        {
            await c.ExecuteAsync(
                "UPDATE AppUser SET PasswordHash = @h WHERE UserId = @id",
                new { id, h = Passwords.Hash(devPw) });
        }
        if (ids.Count > 0)
        {
            app.Logger.LogInformation("Set the dev password on {Count} users", ids.Count);
        }
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Could not set dev passwords — is the database up?");
    }
}

// Versions whose stored roll-up is missing (seed data, older imports) get one, so lists and exports show totals.
try
{
    await using var w = await Work.Begin(app.Services, CurrentUser.System);
    var missing = (await w.Query<long>("""
        SELECT v.VersionId
        FROM ProjectVersion v
        WHERE NOT EXISTS (SELECT 1 FROM RollupLine r WHERE r.VersionId = v.VersionId)
           OR EXISTS (SELECT 1 FROM Trade t WHERE t.VersionId = v.VersionId AND t.NeedsRecalc)
        """)).ToList();
    foreach (var vid in missing)
    {
        await Preconic.Calc.Recalc.Version(w, vid, "startup");
    }
    await w.Commit();
    if (missing.Count > 0)
    {
        app.Logger.LogInformation("Recalculated {Count} versions at startup", missing.Count);
    }
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Startup recalculation skipped");
}
app.Run();

public partial class Program;
