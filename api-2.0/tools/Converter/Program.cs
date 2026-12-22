// Converts Preconic.Api minimal-API "XEndpoints" classes into MVC controllers + models + services.
//   dotnet run --project tools/Converter -- <api/src/Preconic.Api> <output folder>
// Build api/ first (the converter reads its compile references and obj/*GlobalUsings.g.cs).
// The output folder gets Controllers/, Models/, Services/ and copies of the other folders; then run tools/Formatter on it
// and copy the hand-written files (Program.cs, ApiControllerBase.cs, HealthController.cs, csproj) next to them.
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

var positional = args.Where(a => !a.StartsWith('-')).ToList();
var msbuildArgs = args.Where(a => a.StartsWith("-p:")).ToArray();   // e.g. -p:NoOpenApi=true
var refsFile = args.SkipWhile(a => a != "--refs").Skip(1).FirstOrDefault();
var src = Path.GetFullPath(positional[0]);
var outDir = Path.GetFullPath(positional[1]);
string Slash(string p) => p.Replace('\\', '/');
var files = Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
    .Where(f => !Slash(f).Contains("/bin/") && (!Slash(f).Contains("/obj/") || f.EndsWith("GlobalUsings.g.cs")))
    .GroupBy(f => Path.GetFileName(f)).SelectMany(g => g.Key.EndsWith("GlobalUsings.g.cs") ? g.Take(1) : g).ToList();
var refPaths = refsFile != null ? File.ReadAllLines(refsFile) : CompileReferences(Directory.GetFiles(src, "*.csproj")[0], msbuildArgs);
var popts = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: ["NO_OPENAPI"]);
var trees = files.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), popts, path: f)).ToList();
var refs = refPaths.Where(File.Exists).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
var comp = CSharpCompilation.Create("x", trees, refs,
    new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));
var errs = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
foreach (var d in errs.Take(5)) Console.WriteLine("COMPILE " + d);
if (errs.Count > 0)
{
    // the conversion depends on knowing every type, so it only runs on code that compiles
    Console.WriteLine($"{errs.Count} compile errors: build {src} first (dotnet build), then run the converter again.");
    return 1;
}

// ---- type renames for name clashes (built below) ----
var renames = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
// ---- names -------------------------------------------------------------------------------------
var ctrlNames = new Dictionary<string, string>
{
    ["AccountEndpoints"] = "Account", ["AdminEndpoints"] = "Admin", ["AiEndpoints"] = "Ai", ["AuthEndpoints"] = "Auth",
    ["DocumentEndpoints"] = "Documents", ["ImportEndpoints"] = "Import", ["PortalEndpoints"] = "Portal",
    ["PreconEndpoints"] = "Precon", ["PricingExtrasEndpoints"] = "PricingExtras", ["ProjectEndpoints"] = "Projects",
    ["ScopeEndpoints"] = "Scope", ["ScopeExtrasEndpoints"] = "ScopeExtras", ["SummaryEndpoints"] = "Summary",
    ["TeamEndpoints"] = "Team", ["TemplateEndpoints"] = "Templates", ["TradeEndpoints"] = "Trades", ["ExportEndpoints"] = "Exports",
};
string ServiceOf(string ep) => ctrlNames[ep] switch
{
    "Import" => "ImportUploadService", "PricingExtras" => "PricingExtrasService", "ScopeExtras" => "ScopeExtrasService",
    var n when n.EndsWith("s") => n[..^1] + "Service", var n => n + "Service",
};
string ModelsFileOf(string ep) => ctrlNames[ep] + "Models";
var nameOverrides = LoadNames(File.Exists(Path.Combine(AppContext.BaseDirectory, "names.txt"))
    ? Path.Combine(AppContext.BaseDirectory, "names.txt") : Path.Combine(Directory.GetCurrentDirectory(), "names.txt"));
static Dictionary<string, string> LoadNames(string p) => File.Exists(p)
    ? File.ReadAllLines(p).Where(l => l.Contains('\t')).Select(l => l.Split('\t')).ToDictionary(a => a[0] + " " + a[1], a => a[2])
    : new();

INamedTypeSymbol? EpClass(ISymbol? s)
{
    for (var t = s as INamedTypeSymbol ?? s?.ContainingType; t != null; t = t.ContainingType)
        if (ctrlNames.ContainsKey(t.Name) && t.ContainingType == null) return t;
    return null;
}
bool IsEndpointsClass(ISymbol? s) => s is INamedTypeSymbol t && ctrlNames.ContainsKey(t.Name) && t.ContainingType == null;
// nested type (directly or deeper) of an endpoints class
bool IsNestedModel(ISymbol? s) => s is INamedTypeSymbol t && t.ContainingType != null && IsEndpointsClass(t.ContainingType);
bool IsServiceMember(ISymbol? s) => s != null && s is not INamedTypeSymbol && s.ContainingType != null && IsEndpointsClass(s.ContainingType)
    && s.Kind is SymbolKind.Method or SymbolKind.Field or SymbolKind.Property
    && s is not IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction };

var controllerBaseMembers = new HashSet<string>
{
    "File", "Content", "Created", "Redirect", "Problem", "NotFound", "Ok", "BadRequest", "Json", "Url", "User", "Request",
    "Response", "ModelState", "Accepted", "Challenge", "Forbid", "SignIn", "SignOut", "StatusCode", "Unauthorized", "Conflict",
    "NoContent", "Empty", "ControllerContext", "HttpContext", "RouteData", "ObjectValidator", "ProblemDetailsFactory",
    "MetadataProvider", "ModelBinderFactory", "Entity", "UnprocessableEntity", "ValidationProblem", "PhysicalFile",
    "LocalRedirect", "CreatedAtAction", "CreatedAtRoute", "AcceptedAtAction", "AcceptedAtRoute", "TryValidateModel",
    "TryUpdateModelAsync", "RedirectToAction", "RedirectToRoute", "RedirectToPage", "Reply",
};
var serviceTypes = new HashSet<string>
{
    "Db", "IConfiguration", "Storage", "IHttpClientFactory", "ILoggerFactory", "IEmailSender", "IHostEnvironment",
    "IWebHostEnvironment", "ProposalQueue", "PresenceTracker", "IMemoryCache",
};

{
    var nested = new List<INamedTypeSymbol>();
    var topLevel = new HashSet<string>();
    void Walk(INamespaceSymbol ns)
    {
        foreach (var t in ns.GetTypeMembers())
        {
            if (ctrlNames.ContainsKey(t.Name)) nested.AddRange(t.GetTypeMembers());
            else topLevel.Add(t.Name);
        }
        foreach (var n in ns.GetNamespaceMembers()) Walk(n);
    }
    Walk(comp.Assembly.GlobalNamespace);
    foreach (var g in nested.GroupBy(t => t.Name))
    {
        if (g.Count() == 1 && !topLevel.Contains(g.Key)) continue;
        foreach (var t in g)
        {
            var prefix = ctrlNames[t.ContainingType!.Name] switch { "Projects" => "Project", "Trades" => "Trade", "Templates" => "Template", "Documents" => "Document", "Exports" => "Export", var x => x };
            var cand = t.Name.StartsWith(prefix) ? "New" + t.Name : prefix + t.Name;
            renames[t] = topLevel.Contains(cand) ? "New" + cand : cand;
            Console.WriteLine($"rename {t.ContainingType!.Name}.{t.Name} -> {renames[t]}");
        }
    }
}

// ---- text edit helper --------------------------------------------------------------------------
string Apply(SourceText text, TextSpan span, List<(int pos, int len, string repl)> edits)
{
    var sb = new StringBuilder(text.ToString(span));
    foreach (var e in edits.Where(e => e.pos >= span.Start && e.pos + e.len <= span.End)
                 .OrderByDescending(e => e.pos).ThenByDescending(e => e.len))
        sb.Remove(e.pos - span.Start, e.len).Insert(e.pos - span.Start, e.repl);
    return sb.ToString();
}

// Edits that qualify / unqualify references to the old XEndpoints classes.
// where: "service:<Ep>" (inside that service), "models" , "controller:<Ep>", "other"
void RefEdits(SyntaxNode root, SemanticModel m, string where, List<(int, int, string)> edits, HashSet<string> needUsing)
{
    foreach (var node in root.DescendantNodes())
    {
        if (node is MemberAccessExpressionSyntax ma && m.GetSymbolInfo(ma.Expression).Symbol is INamedTypeSymbol lt && IsEndpointsClass(lt))
        {
            var mem = m.GetSymbolInfo(ma.Name).Symbol ?? m.GetSymbolInfo(ma).CandidateSymbols.FirstOrDefault();
            if (mem is INamedTypeSymbol) { edits.Add((ma.Expression.SpanStart, ma.OperatorToken.Span.End - ma.Expression.SpanStart, "")); needUsing.Add("Preconic.Models"); }
            else { edits.Add((ma.Expression.SpanStart, ma.Expression.Span.Length, ServiceOf(lt.Name))); needUsing.Add("Preconic.Services"); }
        }
        else if (node is QualifiedNameSyntax qn && m.GetSymbolInfo(qn.Left).Symbol is INamedTypeSymbol qt && IsEndpointsClass(qt))
        {
            edits.Add((qn.Left.SpanStart, qn.DotToken.Span.End - qn.Left.SpanStart, "")); needUsing.Add("Preconic.Models");
        }
        if (node is SimpleNameSyntax sn && (m.GetSymbolInfo(sn).Symbol ?? m.GetSymbolInfo(sn).CandidateSymbols.FirstOrDefault()) is INamedTypeSymbol rs
            && renames.TryGetValue(rs.OriginalDefinition, out var newName))
            edits.Add((sn.Identifier.SpanStart, sn.Identifier.Span.Length, newName));
        else if (node is ConstructorDeclarationSyntax cd && m.GetDeclaredSymbol(cd)?.ContainingType is { } ct && renames.TryGetValue(ct, out var cn))
            edits.Add((cd.Identifier.SpanStart, cd.Identifier.Span.Length, cn));
        if (node is IdentifierNameSyntax idn)
        {
            if (idn.Parent is QualifiedNameSyntax q && q.Right == idn) continue;
            if (idn.Parent is MemberAccessExpressionSyntax pma && pma.Name == idn) continue;
            if (idn.Parent is MemberBindingExpressionSyntax) continue;
            var sym = m.GetSymbolInfo(idn).Symbol ?? m.GetSymbolInfo(idn).CandidateSymbols.FirstOrDefault();
            if (sym == null) continue;
            if (IsServiceMember(sym) && !(where == "service:" + sym.ContainingType!.Name))
            {
                // unqualified use of a helper from the old endpoints class
                if (idn.Parent is NameColonSyntax or NameEqualsSyntax) continue;
                if (idn.Parent is AssignmentExpressionSyntax asg && asg.Left == idn && asg.Parent is InitializerExpressionSyntax) continue;
                edits.Add((idn.SpanStart, 0, ServiceOf(sym.ContainingType!.Name) + "."));
                needUsing.Add("Preconic.Services");
            }
            else if (IsNestedModel(sym)) needUsing.Add("Preconic.Models");
            else if (where.StartsWith("controller:") && controllerBaseMembers.Contains(idn.Identifier.Text) && sym is INamedTypeSymbol or INamespaceSymbol)
            {
                edits.Add((idn.SpanStart, idn.Span.Length, sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
            }
        }
    }
}

// ---- per endpoints file ------------------------------------------------------------------------
var routeTable = new List<string>();
var modelTypeNames = new Dictionary<string, string>();
Directory.CreateDirectory(Path.Combine(outDir, "Controllers"));
Directory.CreateDirectory(Path.Combine(outDir, "Models"));
Directory.CreateDirectory(Path.Combine(outDir, "Services"));
var handled = new HashSet<string>();

foreach (var tree in trees)
{
    var root = (CompilationUnitSyntax)tree.GetRoot();
    var cls = root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault(c => ctrlNames.ContainsKey(c.Identifier.Text) && c.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax);
    if (cls == null) continue;
    handled.Add(tree.FilePath);
    var ep = cls.Identifier.Text;
    var m = comp.GetSemanticModel(tree);
    var text = tree.GetText();
    var ns = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().First().Name.ToString();
    var usings = root.Usings.Select(u => u.ToString()).Where(u => !u.Contains("Preconic.Endpoints")).ToList();
    if (ns != "Preconic.Endpoints" && !usings.Contains($"using {ns};")) usings.Add($"using {ns};");

    var mapMethod = cls.Members.OfType<MethodDeclarationSyntax>().Single(x => x.Identifier.Text == "Map");
    var types = cls.Members.OfType<BaseTypeDeclarationSyntax>().Cast<MemberDeclarationSyntax>()
        .Concat(cls.Members.OfType<DelegateDeclarationSyntax>()).OrderBy(x => x.SpanStart).ToList();
    var others = cls.Members.Where(x => x != mapMethod && !types.Contains(x)).ToList();

    // ---- models
    {
        var edits = new List<(int, int, string)>(); var need = new HashSet<string>();
        foreach (var t in types) RefEdits(t, m, "models", edits, need);
        foreach (var t in types)
            if (m.GetDeclaredSymbol(t) is { } dsym && renames.TryGetValue(dsym, out var dn))
            {
                var tok = t is BaseTypeDeclarationSyntax bt ? bt.Identifier : ((DelegateDeclarationSyntax)t).Identifier;
                edits.Add((tok.SpanStart, tok.Span.Length, dn));
            }
        var sb = new StringBuilder();
        foreach (var t in types)
        {
            var full = t.GetLeadingTrivia().ToFullString();
            var body = Apply(text, t.Span, edits);
            // accessibility: nested private/default -> top-level internal; keep public
            var mods = t is BaseTypeDeclarationSyntax b ? b.Modifiers : ((DelegateDeclarationSyntax)t).Modifiers;
            var modsText = string.Join(" ", mods.Select(x => x.Text));
            var head = mods.Count > 0 ? body[(mods.Span.End - t.SpanStart)..] : body;
            var newMods = mods.Where(x => !x.IsKind(SyntaxKind.PrivateKeyword) && !x.IsKind(SyntaxKind.ProtectedKeyword) && !x.IsKind(SyntaxKind.StaticKeyword) || (x.IsKind(SyntaxKind.StaticKeyword) && t is ClassDeclarationSyntax)).Select(x => x.Text).ToList();
            if (!newMods.Contains("public") && !newMods.Contains("internal")) newMods.Insert(0, "public");
            if (newMods.Contains("internal")) { newMods.Remove("internal"); newMods.Insert(0, "public"); }
            var decl = string.Join(" ", newMods) + (mods.Count > 0 ? head : " " + head);
            sb.Append(Dedent(LeadingComments(full), 4)).Append(Dedent(decl, 4)).Append("\n\n");
            modelTypeNames.TryAdd(((t as BaseTypeDeclarationSyntax)?.Identifier ?? ((DelegateDeclarationSyntax)t).Identifier).Text, ep);
        }
        if (types.Count > 0)
        {
            var u = usings.Concat(need.Where(n => n != "Preconic.Models").Select(n => $"using {n};")).Distinct().OrderBy(UsingOrder).ThenBy(x => x).ToList();
            var file = string.Join("\n", u) + "\n\nnamespace Preconic.Models;\n\n" + $"// Request and response shapes for the {Words(ctrlNames[ep])} endpoints ({ctrlNames[ep]}Controller).\n\n" + sb.ToString().TrimEnd() + "\n";
            File.WriteAllText(Path.Combine(outDir, "Models", ModelsFileOf(ep) + ".cs"), file);
        }
    }

    // ---- service (helpers, consts, fields)
    {
        var edits = new List<(int, int, string)>(); var need = new HashSet<string>();
        foreach (var o in others) RefEdits(o, m, "service:" + ep, edits, need);
        var sb = new StringBuilder();
        foreach (var o in others)
        {
            var lead = LeadingComments(o.GetLeadingTrivia().ToFullString());
            var body = Apply(text, o.Span, edits);
            var mods = o.Modifiers;
            if (!mods.Any(x => x.IsKind(SyntaxKind.PublicKeyword) || x.IsKind(SyntaxKind.InternalKeyword)))
            {
                var priv = mods.FirstOrDefault(x => x.IsKind(SyntaxKind.PrivateKeyword));
                if (priv != default) body = body.Remove(priv.SpanStart - o.SpanStart, priv.Span.Length).Insert(priv.SpanStart - o.SpanStart, "internal");
                else
                {
                    var at = o is BaseFieldDeclarationSyntax || mods.Count > 0 ? (mods.Count > 0 ? mods.First().SpanStart : o.SpanStart) : o.SpanStart;
                    if (o.AttributeLists.Count > 0) at = mods.Count > 0 ? mods.First().SpanStart : ((o as MethodDeclarationSyntax)?.ReturnType.SpanStart ?? (o as BaseFieldDeclarationSyntax)?.Declaration.SpanStart ?? o.SpanStart);
                    body = body.Insert(at - o.SpanStart, "internal ");
                }
            }
            sb.Append(lead).Append("    ").Append(body).Append("\n\n");
        }
        need.Add("Preconic.Models");
        var u = usings.Concat(need.Where(n => n != "Preconic.Services").Select(n => $"using {n};")).Distinct().OrderBy(UsingOrder).ThenBy(x => x).ToList();
        var doc = LeadingComments(cls.GetLeadingTrivia().ToFullString());
        var file = string.Join("\n", u) + "\n\nnamespace Preconic.Services;\n\n"
            + $"/// <summary>Queries and helpers shared by the {Words(ctrlNames[ep])} endpoints and other parts of the API.</summary>\n"
            + $"public static class {ServiceOf(ep)}\n{{\n" + sb.ToString().TrimEnd() + "\n}\n";
        if (others.Count > 0) File.WriteAllText(Path.Combine(outDir, "Services", ServiceOf(ep) + ".cs"), file);
    }

    // ---- controller
    {
        var edits = new List<(int, int, string)>(); var need = new HashSet<string>();
        RefEdits(mapMethod.Body!, m, "controller:" + ep, edits, need);
        var ctorParams = new List<(string type, string name)>();
        var actions = new List<string>();
        var usedNames = new HashSet<string>();
        var extraUsings = new HashSet<string> { "Microsoft.AspNetCore.Mvc" };
        foreach (var st in mapMethod.Body!.Statements)
        {
            var inv = (InvocationExpressionSyntax)((ExpressionStatementSyntax)st).Expression;
            // unwind chain: api.MapX(...).AllowAnonymous().RequireRateLimiting(..)
            var chain = new List<InvocationExpressionSyntax>();
            var cur = inv;
            while (cur.Expression is MemberAccessExpressionSyntax mae && mae.Expression is InvocationExpressionSyntax innerInv) { chain.Add(cur); cur = innerInv; }
            var mapCall = cur;
            var verb = ((MemberAccessExpressionSyntax)mapCall.Expression).Name.Identifier.Text["Map".Length..];
            var route = ((LiteralExpressionSyntax)mapCall.ArgumentList.Arguments[0].Expression).Token.ValueText;
            var lam = (ParenthesizedLambdaExpressionSyntax)mapCall.ArgumentList.Arguments[1].Expression;
            var attrs = new List<string>();
            foreach (var c in chain.AsEnumerable().Reverse())
            {
                var n = ((MemberAccessExpressionSyntax)c.Expression).Name.Identifier.Text;
                if (n == "AllowAnonymous") { attrs.Add("[AllowAnonymous]"); extraUsings.Add("Microsoft.AspNetCore.Authorization"); }
                else if (n == "RequireRateLimiting") { attrs.Add($"[EnableRateLimiting({c.ArgumentList.Arguments[0]})]"); extraUsings.Add("Microsoft.AspNetCore.RateLimiting"); }
                else if (n == "DisableAntiforgery") { }
                else throw new Exception("chain " + n);
            }
            var routeParams = Regex.Matches(route, @"\{(\w+)").Select(x => x.Groups[1].Value).ToHashSet();
            var lamEdits = new List<(int, int, string)>(edits);
            var ps = new List<string>();
            foreach (var p in lam.ParameterList.Parameters)
            {
                var ptype = p.Type!.ToString();
                var psym = m.GetDeclaredSymbol(p)!;
                var pname = p.Identifier.Text;
                string? renameTo = null;
                if (ptype == "HttpContext") renameTo = "HttpContext";
                else if (serviceTypes.Contains(ptype) || ptype.StartsWith("IHubContext<"))
                {
                    var existing = ctorParams.FirstOrDefault(x => x.type == ptype);
                    if (existing.type == null) { ctorParams.Add((ptype, pname)); existing = (ptype, pname); }
                    if (existing.name != pname) renameTo = existing.name;
                }
                else
                {
                    var isRoute = routeParams.Contains(pname);
                    var t = psym.Type;
                    var simple = t.SpecialType != SpecialType.None || t.Name is "Guid" or "DateOnly" or "DateTime" || (t is INamedTypeSymbol nt && nt.IsGenericType && nt.Name == "Nullable");
                    var attr = isRoute ? "" : simple ? (t.NullableAnnotation == NullableAnnotation.Annotated || t.Name == "Nullable" || p.Default != null ? "[FromQuery] " : "[FromQuery, BindRequired] ") : "[FromBody] ";
                    if (attr.Contains("BindRequired")) extraUsings.Add("Microsoft.AspNetCore.Mvc.ModelBinding");
                    ps.Add(attr + Apply(text, p.Span, edits));
                }
                if (renameTo != null)
                    foreach (var idn in lam.Body.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.Text == pname && SymbolEqualityComparer.Default.Equals(m.GetSymbolInfo(i).Symbol, psym)))
                        lamEdits.Add((idn.SpanStart, idn.Span.Length, renameTo));
            }
            // returns
            var isAsync = lam.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
            var lsym = (IMethodSymbol)m.GetSymbolInfo(lam).Symbol!;
            var ret = lsym.ReturnType;
            ITypeSymbol? inner = ret;
            var returnsTaskOnly = false;
            if (ret is INamedTypeSymbol rnt && rnt.Name is "Task" or "ValueTask") { if (rnt.IsGenericType) inner = rnt.TypeArguments[0]; else { inner = null; returnsTaskOnly = true; } }
            if (ret.SpecialType == SpecialType.System_Void) inner = null;
            var makeAsync = isAsync || (ret is INamedTypeSymbol { Name: "Task" });
            string body;
            if (lam.Block is { } block)
            {
                foreach (var rs in ReturnsOf(block)) if (rs.Expression is { } e) WrapReturn(e, m, lamEdits, isAsync ? "" : (inner != null && ret.Name == "Task" ? "await " : ""));
                body = Dedent(Apply(text, block.Span, lamEdits), 4, firstLine: false);
            }
            else
            {
                var e = (ExpressionSyntax)lam.Body;
                var exprText = Apply(text, e.Span, lamEdits.Where(x => true).ToList());
                if (inner == null) body = "{\n        " + (returnsTaskOnly && !isAsync ? "await " : "") + exprText + ";\n    }";
                else
                {
                    var wrapped = new List<(int, int, string)>(lamEdits);
                    WrapReturn(e, m, wrapped, isAsync ? "" : (ret.Name == "Task" ? "await " : ""));
                    body = "{\n        return " + Dedent(Apply(text, e.Span, wrapped), 4, firstLine: false) + ";\n    }";
                }
            }
            var key = verb.ToUpper() + " " + route;
            var name = nameOverrides.GetValueOrDefault(key) ?? ActionName(verb, route);
            var baseName = name; var k2 = 2;
            while (!usedNames.Add(name)) name = baseName + k2++;
            routeTable.Add($"{verb.ToUpper()}\t{route}\t{name}\t{ctrlNames[ep]}");
            var sig = inner == null
                ? (makeAsync ? "public async Task " : "public void ")
                : (makeAsync ? "public async Task<IActionResult> " : "public IActionResult ");
            var lead = LeadingComments(st.GetLeadingTrivia().ToFullString());
            var sb = new StringBuilder();
            sb.Append(Dedent(lead, 4));
            foreach (var a in attrs) sb.Append("    ").Append(a).Append('\n');
            sb.Append($"    [Http{verb}(\"{route.TrimStart('/')}\")]\n");
            sb.Append("    ").Append(sig).Append(name).Append('(').Append(string.Join(", ", ps)).Append(")\n    ").Append(body.TrimStart());
            actions.Add(sb.ToString());
        }
        var tagArg = TagFor(ep);
        need.Add("Preconic.Models");
        var u = usings.Concat(need.Select(n => $"using {n};")).Concat(extraUsings.Select(n => $"using {n};")).Distinct().OrderBy(UsingOrder).ThenBy(x => x).ToList();
        var ctor = ctorParams.Count == 0 ? "" : "(" + string.Join(", ", ctorParams.Select(c => c.type + " " + c.name)) + ")";
        var doc = LeadingComments(cls.GetLeadingTrivia().ToFullString());
        var file = string.Join("\n", u) + "\n\nnamespace Preconic.Controllers;\n\n" + doc
            + (tagArg != null ? $"[Tags(\"{tagArg}\")]\n" : "")
            + $"public sealed class {ctrlNames[ep]}Controller{ctor} : ApiControllerBase\n{{\n"
            + string.Join("\n\n", actions) + "\n}\n";
        File.WriteAllText(Path.Combine(outDir, "Controllers", ctrlNames[ep] + "Controller.cs"), file);
    }
}

// ---- copy every other file with references rewritten --------------------------------------------
foreach (var tree in trees)
{
    if (handled.Contains(tree.FilePath) || Slash(tree.FilePath).Contains("/obj/")) continue;
    var rel = Path.GetRelativePath(src, tree.FilePath);
    if (rel == "Program.cs") continue;
    var m = comp.GetSemanticModel(tree);
    var edits = new List<(int, int, string)>(); var need = new HashSet<string>();
    var root = (CompilationUnitSyntax)tree.GetRoot();
    RefEdits(root, m, "other", edits, need);
    foreach (var u in root.Usings.Where(u => u.Name!.ToString() == "Preconic.Endpoints"))
        edits.Add((u.SpanStart, u.Span.Length, string.Join("\n", need.Select(n => $"using {n};").DefaultIfEmpty("using Preconic.Models;"))));
    var txt = Apply(tree.GetText(), root.FullSpan, edits);
    if (!root.Usings.Any(u => u.Name!.ToString() == "Preconic.Endpoints") && need.Count > 0)
        txt = string.Join("\n", need.Select(n => $"using {n};")) + "\n" + txt;
    var dest = Path.Combine(outDir, rel);
    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
    File.WriteAllText(dest, txt);
}
File.WriteAllLines(Path.Combine(outDir, "routes.tsv"), routeTable);
Console.WriteLine($"done: {routeTable.Count} actions");
return 0;

// =================================================================================================
static string[] CompileReferences(string csproj, string[] extra)
{
    // the same assemblies the compiler gets when api/ is built (packages + ASP.NET Core reference assemblies)
    var psi = new System.Diagnostics.ProcessStartInfo("dotnet",
        ["msbuild", csproj, "-t:FindReferenceAssembliesForReferences", "-getItem:ReferencePathWithRefAssemblies", "-nologo", .. extra])
    { RedirectStandardOutput = true, UseShellExecute = false };
    using var p = System.Diagnostics.Process.Start(psi)!;
    var json = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return Regex.Matches(json, "\"Identity\":\\s*\"([^\"]+)\"").Select(m => Regex.Unescape(m.Groups[1].Value)).ToArray();
}


static IEnumerable<ReturnStatementSyntax> ReturnsOf(SyntaxNode n)
{
    foreach (var c in n.ChildNodes())
    {
        if (c is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax) continue;
        if (c is ReturnStatementSyntax r) yield return r;
        foreach (var x in ReturnsOf(c)) yield return x;
    }
}

void WrapReturn(ExpressionSyntax e, SemanticModel m, List<(int, int, string)> edits, string awaitPrefix)
{
    var t = m.GetTypeInfo(e).Type;
    if (awaitPrefix != "" && t is INamedTypeSymbol { Name: "Task", IsGenericType: true } tt) t = tt.TypeArguments[0];
    if (e is ConditionalExpressionSyntax ce)
    {
        WrapReturn(ce.WhenTrue, m, edits, awaitPrefix); WrapReturn(ce.WhenFalse, m, edits, awaitPrefix); return;
    }
    if (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "Results" } } ma } inv)
    {
        var n = ma.Name.Identifier.Text;
        var span = (ma.SpanStart, ma.Span.Length);
        switch (n)
        {
            case "Ok" or "Created" or "NoContent" or "Accepted" or "Content": edits.Add((span.Item1, span.Item2, n)); return;
            case "Text": edits.Add((span.Item1, span.Item2, "Content")); return;
            case "Json": edits.Add((span.Item1, span.Item2, "new JsonResult")); return;
            case "File":
                var a0 = m.GetTypeInfo(inv.ArgumentList.Arguments[0].Expression).Type;
                edits.Add((span.Item1, span.Item2, a0?.SpecialType == SpecialType.System_String ? "PhysicalFile" : "File")); return;
            default: throw new Exception("Results." + n);
        }
    }
    var isResult = t != null && (t.Name == "IResult" || t.AllInterfaces.Any(i => i.Name == "IResult"));
    var wrap = isResult || t?.SpecialType == SpecialType.System_Object || t is IDynamicTypeSymbol ? "Reply(" : "Ok(";
    edits.Add((e.SpanStart, 0, wrap + awaitPrefix));
    edits.Add((e.Span.End, 0, ")"));
}

static string LeadingComments(string trivia)
{
    // keep comment lines (and doc comments), drop blank lines
    var lines = trivia.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).ToList();
    return lines.Count == 0 ? "" : string.Join("\n", lines.Select(l => l.TrimEnd())) + "\n";
}

static string Dedent(string s, int n, bool firstLine = true)
{
    var lines = s.Split('\n');
    for (var i = firstLine ? 0 : 1; i < lines.Length; i++)
    {
        var l = lines[i]; var k = 0;
        while (k < n && k < l.Length && l[k] == ' ') k++;
        lines[i] = l[k..];
    }
    return string.Join("\n", lines);
}

static int UsingOrder(string u) => u.StartsWith("using System") ? 0 : u.StartsWith("using Microsoft") ? 1 : u.StartsWith("using Preconic") ? 3 : 2;

static string Words(string pascal) => Regex.Replace(pascal, "(?<=[a-z])(?=[A-Z])", " ").ToLower().Replace("ai", "AI");

string? TagFor(string ep)
{
    var prog = File.ReadAllText(Path.Combine(src, "Program.cs"));
    var mm = Regex.Match(prog, ep + @"\.Map\(api\.MapGroup\(""""\)\.WithTags\(""([^""]+)""\)\)");
    return mm.Success ? mm.Groups[1].Value : null;
}

static string ActionName(string verb, string route)
{
    var segs = route.Trim('/').Split('/');
    int lastParam = Array.FindLastIndex(segs, s => s.StartsWith('{'));
    var tail = segs.Skip(lastParam + 1).Where(s => !s.StartsWith('{')).ToList();
    string P(string s) => string.Concat(Regex.Split(s, "[-_]").Select(w => w.Length == 0 ? "" : char.ToUpper(w[0]) + w[1..]));
    string Sing(string s) => s.EndsWith("ies") ? s[..^3] + "y" : s.EndsWith("sses") ? s[..^2] : s.EndsWith("s") && !s.EndsWith("ss") ? s[..^1] : s;
    string noun;
    if (tail.Count == 0)
    {
        var before = lastParam > 0 ? segs[lastParam - 1] : "item";
        noun = P(Sing(before));
    }
    else noun = string.Concat(tail.Select(P));
    var v = verb switch { "Get" => "Get", "Post" => "Create", "Put" => "Set", "Patch" => "Update", "Delete" => "Delete", _ => verb };
    if (verb == "Post" && tail.Count > 0) noun = string.Concat(tail.Take(tail.Count - 1).Select(P)) + P(Sing(tail[^1]));
    return v + noun;
}
