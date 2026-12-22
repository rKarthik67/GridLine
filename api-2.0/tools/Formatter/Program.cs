// Re-formats C# files for readability: one member / statement per line, braces on if/foreach bodies,
// SQL strings as multi-line raw strings, and wrapping of lines longer than the limit.
// Never changes what the code does (only whitespace, braces around single statements, and string splitting).
//   dotnet run --project tools/Formatter -- <file-or-folder>... [--max 120]
// Each file is checked after formatting: if it no longer parses, or its tokens changed in any other way than
// braces / trailing commas / string splitting, the file is left as it was.
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

var max = 120;
var paths = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--max") max = int.Parse(args[++i]);
    else paths.Add(args[i]);
}
var files = paths.SelectMany(p => Directory.Exists(p) ? Directory.GetFiles(p, "*.cs", SearchOption.AllDirectories) : [p]).Where(f => !f.Replace('\\', '/').Contains("/obj/") && !f.Replace('\\', '/').Contains("/bin/")).ToList();
var popts = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: ["NO_OPENAPI"]);
var totalLeft = 0;
foreach (var f in files)
{
    var before = File.ReadAllText(f);
    var fm = new Formatter(max, popts);
    var after = fm.Run(before);
    var t0 = CSharpSyntaxTree.ParseText(before, popts);
    var t1 = CSharpSyntaxTree.ParseText(after, popts);
    if (t1.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) && !t0.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
    {
        Console.WriteLine($"!! {f}: formatting produced a parse error, file left unchanged");
        foreach (var d in t1.GetDiagnostics().Take(3)) Console.WriteLine("   " + d);
        continue;
    }
    if (!Formatter.SameTokens(t0.GetRoot(), t1.GetRoot()))
    {
        Console.WriteLine($"!! {f}: tokens changed unexpectedly, file left unchanged");
        continue;
    }
    if (after != before) File.WriteAllText(f, after);
    var left = after.Split('\n').Count(l => l.TrimEnd().Length > max);
    totalLeft += left;
    Console.WriteLine($"{Path.GetFileName(f),-32} edits {fm.Edits,5}   long lines left {left}");
}
Console.WriteLine($"long lines left in total: {totalLeft}");

sealed class Formatter(int max, CSharpParseOptions popts)
{
    public int Edits;
    string text = "";
    SyntaxNode root = null!;
    readonly HashSet<string> giveUp = [];

    void Parse() => root = CSharpSyntaxTree.ParseText(text, popts).GetRoot();

    void Replace(int start, int length, string with)
    {
        text = text.Remove(start, length).Insert(start, with);
        Edits++;
        Parse();
    }

    public string Run(string src)
    {
        text = src.Replace("\r\n", "\n");
        Parse();
        var guard = 0;
        while (guard++ < 20000 && (MemberPerLine() || StatementPerLine() || EmbeddedToBlock() || ElseOnOwnLine())) { }
        while (guard++ < 40000 && FixLongLine()) { }
        NormalizeRawStrings();
        text = string.Join("\n", text.Split('\n').Select(l => l.TrimEnd()));
        return text;
    }

    // ------------------------------------------------------------------ helpers
    int LineStart(int pos) => pos == 0 ? 0 : text.LastIndexOf('\n', pos - 1) + 1;
    int LineEnd(int pos) { var e = text.IndexOf('\n', pos); return e < 0 ? text.Length : e; }
    int IndentAt(int pos)
    {
        var s = LineStart(pos); var i = s;
        while (i < text.Length && text[i] == ' ') i++;
        return i - s;
    }
    bool SameLine(int a, int b) => !text.AsSpan(Math.Min(a, b), Math.Abs(b - a)).Contains('\n');
    static string Sp(int n) => new(' ', Math.Max(0, n));

    /// <summary>Text of a node with continuation lines moved by delta spaces.</summary>
    string Shift(string s, int delta)
    {
        if (delta == 0 || !s.Contains('\n')) return s;
        var lines = s.Split('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            if (delta > 0) lines[i] = Sp(delta) + lines[i];
            else { var k = 0; while (k < -delta && k < lines[i].Length && lines[i][k] == ' ') k++; lines[i] = lines[i][k..]; }
        }
        return string.Join("\n", lines);
    }

    static bool HasComments(SyntaxNode n) => n.DescendantTrivia(descendIntoTrivia: true).Any(t =>
        t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia) || t.IsDirective);

    static bool HasOwnComments(SyntaxNodeOrTokenList items) => items.Any(i =>
        (i.GetLeadingTrivia().Concat(i.GetTrailingTrivia())).Any(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia) || t.IsDirective));

    public static bool SameTokens(SyntaxNode a, SyntaxNode b)
    {
        // braces may be added around single statements and strings may be split / turned into raw strings,
        // so compare the code with those normalised away
        static string Norm(SyntaxNode n)
        {
            var sb = new StringBuilder();
            foreach (var t in n.DescendantTokens())
            {
                if (t.IsKind(SyntaxKind.OpenBraceToken) || t.IsKind(SyntaxKind.CloseBraceToken)) continue;
                // a trailing comma in a multi-line initializer does not change anything
                if (t.IsKind(SyntaxKind.CommaToken) && (t.GetNextToken().IsKind(SyntaxKind.CloseBraceToken) || t.GetNextToken().IsKind(SyntaxKind.CloseBracketToken))) continue;
                if (t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.InterpolatedStringTextToken)
                    || t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) || t.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                    || t.IsKind(SyntaxKind.InterpolatedStringStartToken) || t.IsKind(SyntaxKind.InterpolatedStringEndToken)
                    || t.IsKind(SyntaxKind.InterpolatedMultiLineRawStringStartToken) || t.IsKind(SyntaxKind.InterpolatedRawStringEndToken)
                    || t.IsKind(SyntaxKind.PlusToken)) continue;
                sb.Append(t.Text).Append(' ');
            }
            return sb.ToString();
        }
        var na = Norm(a); var nb = Norm(b);
        if (na != nb)
        {
            var i = 0; while (i < na.Length && i < nb.Length && na[i] == nb[i]) i++;
            Console.WriteLine("   before: " + na.Substring(Math.Max(0, i - 80), Math.Min(160, na.Length - Math.Max(0, i - 80))));
            Console.WriteLine("   after : " + nb.Substring(Math.Max(0, i - 80), Math.Min(160, nb.Length - Math.Max(0, i - 80))));
        }
        return na == nb;
    }

    // ------------------------------------------------------------------ structure
    bool MemberPerLine()
    {
        // class X { A; B; } on one line (or { A; on the first line): braces on their own lines, one member per line
        foreach (var t in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (t.Members.Count < 2 || t.OpenBraceToken.IsMissing) continue;
            if (!SameLine(t.OpenBraceToken.Span.End, t.Members[0].SpanStart) && !SameLine(t.Members[^1].Span.End, t.CloseBraceToken.SpanStart)) continue;
            var ind = IndentAt(t.SpanStart);
            var sb = new StringBuilder();
            foreach (var m in t.Members)
            {
                foreach (var tr in m.GetLeadingTrivia())
                    if (tr.IsKind(SyntaxKind.SingleLineCommentTrivia) || tr.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || tr.IsKind(SyntaxKind.MultiLineCommentTrivia))
                        foreach (var cl in tr.ToFullString().TrimEnd().Split('\n'))
                            sb.Append(Sp(ind + 4)).Append(cl.Trim().StartsWith("///") || cl.Trim().StartsWith("//") ? cl.Trim() : cl.Trim()).Append('\n');
                sb.Append(Sp(ind + 4)).Append(Shift(m.ToString(), ind + 4 - IndentAt(m.SpanStart))).Append('\n');
            }
            var prev = t.OpenBraceToken.GetPreviousToken();
            Replace(prev.Span.End, t.CloseBraceToken.Span.End - prev.Span.End, "\n" + Sp(ind) + "{\n" + sb + Sp(ind) + "}");
            return true;
        }
        foreach (var t in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var ms = t.Members;
            for (var i = 1; i < ms.Count; i++)
                if (SameLine(ms[i - 1].Span.End, ms[i].SpanStart))
                {
                    var ind = IndentAt(ms[i - 1].SpanStart);
                    Replace(ms[i - 1].Span.End, ms[i].SpanStart - ms[i - 1].Span.End, "\n" + Sp(ind));
                    return true;
                }
        }
        return false;
    }

    bool StatementPerLine()
    {
        foreach (var b in root.DescendantNodes().Where(n => n is BlockSyntax or SwitchSectionSyntax))
        {
            var ss = b is BlockSyntax bl ? bl.Statements : ((SwitchSectionSyntax)b).Statements;
            for (var i = 1; i < ss.Count; i++)
                if (SameLine(ss[i - 1].Span.End, ss[i].SpanStart))
                {
                    var ind = IndentAt(ss[i - 1].SpanStart);
                    Replace(ss[i - 1].Span.End, ss[i].SpanStart - ss[i - 1].Span.End, "\n" + Sp(ind));
                    return true;
                }
        }
        return false;
    }

    bool EmbeddedToBlock()
    {
        foreach (var n in root.DescendantNodes())
        {
            StatementSyntax? body = n switch
            {
                IfStatementSyntax s => s.Statement,
                ElseClauseSyntax e when e.Statement is not IfStatementSyntax => e.Statement,
                ForEachStatementSyntax s => s.Statement,
                ForStatementSyntax s => s.Statement,
                WhileStatementSyntax s => s.Statement,
                UsingStatementSyntax s when s.Statement is not UsingStatementSyntax => s.Statement,
                LockStatementSyntax s => s.Statement,
                _ => null,
            };
            if (body == null || body is BlockSyntax || body is EmptyStatementSyntax) continue;
            if (n is ElseClauseSyntax && body is IfStatementSyntax) continue;
            var anchor = n is ElseClauseSyntax ec ? ec.ElseKeyword.SpanStart : n.SpanStart;
            var ind = IndentAt(anchor);
            var prevEnd = body.GetFirstToken().GetPreviousToken().Span.End;   // the ')' or 'else'
            var bodyText = body.ToString();
            var oldLineIndent = IndentAt(body.SpanStart);
            var startsOwnLine = !SameLine(prevEnd, body.SpanStart);
            var moved = Shift(bodyText, ind + 4 - (startsOwnLine ? oldLineIndent : IndentAt(body.SpanStart)));
            Replace(prevEnd, body.Span.End - prevEnd, "\n" + Sp(ind) + "{\n" + Sp(ind + 4) + moved + "\n" + Sp(ind) + "}");
            return true;
        }
        return false;
    }

    bool ElseOnOwnLine()
    {
        foreach (var e in root.DescendantNodes().OfType<ElseClauseSyntax>())
        {
            var prev = e.ElseKeyword.GetPreviousToken();
            if (prev.IsKind(SyntaxKind.CloseBraceToken) && SameLine(prev.Span.End, e.ElseKeyword.SpanStart))
            {
                Replace(prev.Span.End, e.ElseKeyword.SpanStart - prev.Span.End, "\n" + Sp(IndentAt(prev.SpanStart)));
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ long lines
    readonly HashSet<int> seen = [];

    bool FixLongLine()
    {
        var snapshot = text;
        var r = FixLongLineOnce(out var line);
        if (r && !seen.Add(text.GetHashCode()))
        {
            // went in a circle: undo and leave that line as it is
            text = snapshot; Parse();
            if (line != null) giveUp.Add(line);
            return true;
        }
        if (r && Environment.GetEnvironmentVariable("FMT_TRACE") == "1") Console.WriteLine("fixed: " + line?.Trim()[..Math.Min(100, line.Trim().Length)]);
        return r;
    }

    bool FixLongLineOnce(out string? fixedLine)
    {
        fixedLine = null;
        var skip = RawContentLines();
        var pos = 0;
        foreach (var line in text.Split('\n'))
        {
            var start = pos;
            pos += line.Length + 1;
            if (line.TrimEnd().Length <= max) continue;
            var trimmed = line.TrimStart();
            if (giveUp.Contains(line)) continue;
            fixedLine = line;
            if (skip.Contains(start))
            {
                if (TrySqlContentLine(start, start + line.Length)) return true;
            }
            else if (trimmed.StartsWith("//"))
            {
                if (WrapComment(start, line)) return true;
            }
            else if (HoistTrailingComment(start, start + line.Length) || TryFix(start, start + line.Length)) return true;
            giveUp.Add(line);
        }
        return false;
    }

    HashSet<int> RawContentLines()
    {
        var set = new HashSet<int>();
        foreach (var t in root.DescendantTokens())
        {
            var multi = t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) || t.IsKind(SyntaxKind.InterpolatedStringTextToken) && t.Text.Contains('\n');
            if (!multi) continue;
            var p = text.IndexOf('\n', t.SpanStart);
            while (p >= 0 && p < t.Span.End)
            {
                var next = text.IndexOf('\n', p + 1);
                if (next < 0 || next <= t.Span.End) set.Add(p + 1);   // whole line inside the string
                p = next;
            }
        }
        return set;
    }

    bool TryFix(int ls, int le)
    {
        var lineSpan = TextSpan.FromBounds(ls, le);
        var nodes = root.DescendantNodes(lineSpan).Where(n => n.Span.IntersectsWith(lineSpan)).ToList();
        // 1. SQL in a normal string -> multi-line raw string
        foreach (var n in nodes)
            if (n.SpanStart >= ls && n.SpanStart < le && TrySql(n)) return true;
        // 1b. a line that starts with the end of a raw string: """, new { ... }); -> break the call's arguments
        if (text[ls..le].TrimStart().StartsWith("\"\"\""))
        {
            var t = root.FindToken(text.IndexOf("\"\"\"", ls));
            var arglist = t.Parent?.AncestorsAndSelf().OfType<ArgumentListSyntax>().FirstOrDefault();
            if (arglist != null && arglist.Arguments.Count > 1 && SameLine(arglist.OpenParenToken.SpanStart, arglist.Arguments[0].SpanStart)
                && !HasOwnComments(arglist.Arguments.GetWithSeparators()))
            {
                var lineInd = IndentAt(arglist.SpanStart);
                var ind = lineInd + 4;
                var items = arglist.Arguments.Select(x => Shift(x.ToString(), ind - IndentAt(x.SpanStart))).ToList();
                Replace(arglist.SpanStart, arglist.Span.Length, "(\n" + string.Join(",\n", items.Select(x => Sp(ind) + x)) + ")");
                return true;
            }
        }
        // 1c. switch expressions with all arms on one line
        foreach (var n in nodes.OrderBy(n => n.SpanStart))
        {
            if (n is SwitchExpressionSyntax sw && sw.Arms.Count > 1 && SameLine(sw.OpenBraceToken.SpanStart, sw.CloseBraceToken.SpanStart) && !HasComments(sw)
                && sw.OpenBraceToken.SpanStart >= ls && sw.OpenBraceToken.SpanStart < le)
            {
                var lineInd = IndentAt(sw.SpanStart);
                var items = sw.Arms.Select(a => a.ToString()).ToList();
                Replace(sw.SwitchKeyword.Span.End, sw.CloseBraceToken.Span.End - sw.SwitchKeyword.Span.End,
                    "\n" + Sp(lineInd) + "{\n" + string.Join("", items.Select(x => Sp(lineInd + 4) + x + ",\n")) + Sp(lineInd) + "}");
                return true;
            }
        }
        // 2. lists: arguments, parameters, anonymous objects, initializers, collection expressions
        var lists = new List<(SyntaxNode node, int open, int count)>();
        var multi = new List<SyntaxNode>();
        foreach (var n in nodes)
        {
            switch (n)
            {
                case ArgumentListSyntax a when a.Arguments.Count > 0 && a.OpenParenToken.SpanStart >= ls && a.OpenParenToken.SpanStart < le:
                    lists.Add((a, a.OpenParenToken.SpanStart, a.Arguments.Count)); break;
                case ParameterListSyntax p when p.Parameters.Count > 1 && p.OpenParenToken.SpanStart >= ls && p.OpenParenToken.SpanStart < le:
                    lists.Add((p, p.OpenParenToken.SpanStart, p.Parameters.Count)); break;
                case AnonymousObjectCreationExpressionSyntax o when o.Initializers.Count > 0 && o.OpenBraceToken.SpanStart >= ls && o.OpenBraceToken.SpanStart < le && SameLine(o.OpenBraceToken.SpanStart, o.CloseBraceToken.SpanStart):
                    lists.Add((o, o.NewKeyword.SpanStart, o.Initializers.Count)); break;
                case AnonymousObjectCreationExpressionSyntax o2 when TwoOnLine(o2.Initializers, ls, le):
                    multi.Add(o2); break;
                case ArgumentListSyntax a2 when a2.Arguments.Count > 2 && TwoOnLine(a2.Arguments, ls, le) && !SameLine(a2.OpenParenToken.SpanStart, a2.CloseParenToken.SpanStart):
                    multi.Add(a2); break;
                case InitializerExpressionSyntax i when i.Expressions.Count > 0 && i.OpenBraceToken.SpanStart >= ls && i.OpenBraceToken.SpanStart < le && SameLine(i.OpenBraceToken.SpanStart, i.CloseBraceToken.SpanStart):
                    lists.Add((i, i.OpenBraceToken.SpanStart, i.Expressions.Count)); break;
                case CollectionExpressionSyntax c when c.Elements.Count > 1 && c.OpenBracketToken.SpanStart >= ls && c.OpenBracketToken.SpanStart < le && SameLine(c.OpenBracketToken.SpanStart, c.CloseBracketToken.SpanStart):
                    lists.Add((c, c.OpenBracketToken.SpanStart, c.Elements.Count)); break;
            }
        }
        // a list already broken over lines but whose single line still is long is not a candidate twice
        var ordered = lists.Where(l => l.count >= 2 && !AlreadyBroken(l.node)).OrderBy(l => l.open)
            .Concat(lists.Where(l => l.count == 1 && !AlreadyBroken(l.node) && l.node.Span.End > le - 1).OrderBy(l => l.open));
        foreach (var l in ordered)
            if (BreakList(l.node, ls)) return true;
        // lists already over several lines but with several items on this long line: one item per line
        foreach (var m in multi.OrderBy(m => m.SpanStart))
        {
            if (m is AnonymousObjectCreationExpressionSyntax o && !HasOwnComments(o.Initializers.GetWithSeparators()))
            {
                var lineInd = IndentAt(o.SpanStart); var ind = lineInd + 4;
                var items = o.Initializers.Select(x => Shift(x.ToString(), ind - IndentAt(x.SpanStart))).ToList();
                Replace(o.SpanStart, o.Span.Length, "new\n" + Sp(lineInd) + "{\n" + string.Join("", items.Select(x => Sp(ind) + x + ",\n")) + Sp(lineInd) + "}");
                return true;
            }
            if (m is ArgumentListSyntax a && !HasOwnComments(a.Arguments.GetWithSeparators()))
            {
                var lineInd = IndentAt(a.SpanStart); var ind = lineInd + 4;
                var items = a.Arguments.Select(x => Shift(x.ToString(), ind - IndentAt(x.SpanStart))).ToList();
                Replace(a.SpanStart, a.Span.Length, "(\n" + string.Join(",\n", items.Select(x => Sp(ind) + x)) + ")");
                return true;
            }
        }
        // 3. ?: and && || ?? chains
        foreach (var n in nodes.OrderBy(n => n.SpanStart))
        {
            if (n is ConditionalExpressionSyntax c && c.QuestionToken.SpanStart < le && c.QuestionToken.SpanStart >= ls && SameLine(c.Condition.Span.End, c.QuestionToken.SpanStart) && !HasComments(c))
            {
                var ind = IndentAt(c.SpanStart) + 4;
                var cond = c.Condition.ToString();
                var wt = Shift(c.WhenTrue.ToString(), ind - IndentAt(c.WhenTrue.SpanStart));
                var wf = Shift(c.WhenFalse.ToString(), ind - IndentAt(c.WhenFalse.SpanStart));
                Replace(c.SpanStart, c.Span.Length, cond + "\n" + Sp(ind) + "? " + wt + "\n" + Sp(ind) + ": " + wf);
                return true;
            }
        }
        foreach (var n in nodes.OrderBy(n => n.SpanStart))
        {
            if (n is BinaryExpressionSyntax be0 && (be0.IsKind(SyntaxKind.LogicalAndExpression) || be0.IsKind(SyntaxKind.LogicalOrExpression)
                || be0.IsKind(SyntaxKind.CoalesceExpression) || be0.IsKind(SyntaxKind.AddExpression)))
            {
                var be = (BinaryExpressionSyntax)n;
                if (be.OperatorToken.SpanStart < ls || be.OperatorToken.SpanStart >= le || HasComments(be)) continue;
                if (be.IsKind(SyntaxKind.AddExpression) && !IsStringConcat(be)) continue;
                if (be.Parent is BinaryExpressionSyntax same && same.RawKind == be.RawKind) continue;
                // flatten the same-operator chain
                var parts = new List<ExpressionSyntax>(); var ops = new List<SyntaxToken>();
                Flatten(be, be.RawKind, parts, ops);
                if (parts.Count < 2) continue;
                if (!ops.Any(o => o.SpanStart >= ls && o.SpanStart < le && SameLine(o.SpanStart, parts[ops.IndexOf(o)].Span.End))) continue;
                var ind = IndentAt(be.SpanStart) + 4;
                var sb = new StringBuilder(parts[0].ToString());
                for (var i = 0; i < ops.Count; i++)
                {
                    var p = parts[i + 1];
                    var pt = Shift(p.ToString(), ind - IndentAt(p.SpanStart));
                    if (be.IsKind(SyntaxKind.AddExpression)) sb.Append(" +\n").Append(Sp(ind)).Append(pt);
                    else sb.Append('\n').Append(Sp(ind)).Append(ops[i].Text).Append(' ').Append(pt);
                }
                Replace(be.SpanStart, be.Span.Length, sb.ToString());
                return true;
            }
        }
        // 4. lambda expression bodies
        foreach (var n in nodes.OrderBy(n => n.SpanStart))
        {
            if (n is LambdaExpressionSyntax lam && lam.ExpressionBody is { } eb && lam.ArrowToken.SpanStart >= ls && lam.ArrowToken.SpanStart < le && SameLine(lam.ArrowToken.SpanStart, eb.SpanStart) && !HasComments(lam))
            {
                var ind = IndentAt(lam.ArrowToken.SpanStart) + 4;
                Replace(lam.ArrowToken.Span.End, eb.Span.End - lam.ArrowToken.Span.End, "\n" + Sp(ind) + Shift(eb.ToString(), ind - IndentAt(eb.SpanStart)));
                return true;
            }
            if (n is ArrowExpressionClauseSyntax ae && ae.ArrowToken.SpanStart >= ls && ae.ArrowToken.SpanStart < le && SameLine(ae.ArrowToken.SpanStart, ae.Expression.SpanStart) && !HasComments(ae))
            {
                var ind = IndentAt(ae.ArrowToken.SpanStart) + 4;
                Replace(ae.ArrowToken.Span.End, ae.Expression.Span.End - ae.ArrowToken.Span.End, "\n" + Sp(ind) + Shift(ae.Expression.ToString(), ind - IndentAt(ae.Expression.SpanStart)));
                return true;
            }
        }
        // 5. long plain strings -> "..." + "..."
        foreach (var n in nodes.OrderBy(n => n.SpanStart))
            if (n.SpanStart >= ls && n.SpanStart < le && TrySplitString(n, le)) return true;
        // 6. fluent chains a.B().C()
        foreach (var n in nodes.OrderBy(n => n.SpanStart))
        {
            if (n is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma && ma.Expression is InvocationExpressionSyntax
                && n.Parent is not MemberAccessExpressionSyntax && !HasComments(n) && ma.OperatorToken.SpanStart >= ls && ma.OperatorToken.SpanStart < le)
            {
                var dots = new List<SyntaxToken>();
                ExpressionSyntax cur = inv;
                while (cur is InvocationExpressionSyntax ci && ci.Expression is MemberAccessExpressionSyntax cm && cm.Expression is InvocationExpressionSyntax)
                { dots.Add(cm.OperatorToken); cur = cm.Expression; }
                if (dots.Count < 1 || dots.All(d => !SameLine(d.SpanStart, d.GetPreviousToken().Span.End))) continue;
                var ind = IndentAt(n.SpanStart) + 4;
                var sb = new StringBuilder(text, n.SpanStart, n.Span.Length, n.Span.Length + 64);
                foreach (var d in dots.OrderByDescending(d => d.SpanStart))
                {
                    var prevEnd = d.GetPreviousToken().Span.End;
                    if (!SameLine(prevEnd, d.SpanStart)) continue;
                    sb.Remove(prevEnd - n.SpanStart, d.SpanStart - prevEnd).Insert(prevEnd - n.SpanStart, "\n" + Sp(ind));
                }
                Replace(n.SpanStart, n.Span.Length, sb.ToString());
                return true;
            }
        }
        return false;
    }

    bool TwoOnLine<T>(SeparatedSyntaxList<T> items, int ls, int le) where T : SyntaxNode
    {
        for (var i = 1; i < items.Count; i++)
            if (items[i].SpanStart >= ls && items[i].SpanStart < le && SameLine(items[i - 1].Span.End, items[i].SpanStart)) return true;
        return false;
    }

    static bool IsStringConcat(BinaryExpressionSyntax b) =>
        b.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>().Any(l => l.IsKind(SyntaxKind.StringLiteralExpression))
        || b.DescendantNodesAndSelf().OfType<InterpolatedStringExpressionSyntax>().Any();

    static void Flatten(ExpressionSyntax e, int kind, List<ExpressionSyntax> parts, List<SyntaxToken> ops)
    {
        if (e is BinaryExpressionSyntax b && b.RawKind == kind)
        {
            Flatten(b.Left, kind, parts, ops);
            ops.Add(b.OperatorToken);
            parts.Add(b.Right);
            return;
        }
        parts.Add(e);
    }

    bool AlreadyBroken(SyntaxNode n) => n switch
    {
        ArgumentListSyntax a => !SameLine(a.OpenParenToken.SpanStart, a.Arguments[0].SpanStart) || a.Arguments.Count > 1 && !SameLine(a.Arguments[0].SpanStart, a.Arguments[^1].SpanStart),
        ParameterListSyntax p => !SameLine(p.OpenParenToken.SpanStart, p.Parameters[0].SpanStart) || !SameLine(p.Parameters[0].SpanStart, p.Parameters[^1].SpanStart),
        _ => false,
    };

    bool BreakList(SyntaxNode n, int ls)
    {
        if (HasOwnComments(n switch
        {
            ArgumentListSyntax a => a.Arguments.GetWithSeparators(),
            ParameterListSyntax p => p.Parameters.GetWithSeparators(),
            AnonymousObjectCreationExpressionSyntax o => o.Initializers.GetWithSeparators(),
            InitializerExpressionSyntax i => i.Expressions.GetWithSeparators(),
            CollectionExpressionSyntax c => c.Elements.GetWithSeparators(),
            _ => default,
        })) return false;
        var lineInd = IndentAt(n.SpanStart);
        var ind = lineInd + 4;
        string Item(SyntaxNode x) => Shift(x.ToString(), ind - IndentAt(x.SpanStart));
        switch (n)
        {
            case ArgumentListSyntax a:
            {
                var items = a.Arguments.Select(Item).ToList();
                var oneLine = string.Join(", ", items);
                var close = a.CloseParenToken;
                var after = text[close.Span.End..LineEnd(close.Span.End)];
                var text1 = !oneLine.Contains('\n') && ind + oneLine.Length + 1 + after.TrimEnd().Length <= max
                    ? "(\n" + Sp(ind) + oneLine + ")"
                    : "(\n" + string.Join(",\n", items.Select(x => Sp(ind) + x)) + ")";
                Replace(a.SpanStart, a.Span.Length, text1);
                return true;
            }
            case ParameterListSyntax p:
            {
                var items = p.Parameters.Select(Item).ToList();
                Replace(p.SpanStart, p.Span.Length, "(\n" + string.Join(",\n", items.Select(x => Sp(ind) + x)) + ")");
                return true;
            }
            case AnonymousObjectCreationExpressionSyntax o:
            {
                var items = o.Initializers.Select(Item).ToList();
                Replace(o.SpanStart, o.Span.Length, "new\n" + Sp(lineInd) + "{\n" + string.Join("", items.Select(x => Sp(ind) + x + ",\n")) + Sp(lineInd) + "}");
                return true;
            }
            case InitializerExpressionSyntax i:
            {
                var items = i.Expressions.Select(Item).ToList();
                var prev = i.OpenBraceToken.GetPreviousToken();
                var startAt = SameLine(prev.Span.End, i.OpenBraceToken.SpanStart) ? prev.Span.End : i.SpanStart;
                Replace(startAt, i.Span.End - startAt, "\n" + Sp(lineInd) + "{\n" + string.Join("", items.Select(x => Sp(ind) + x + ",\n")) + Sp(lineInd) + "}");
                return true;
            }
            case CollectionExpressionSyntax c:
            {
                var items = c.Elements.Select(Item).ToList();
                Replace(c.SpanStart, c.Span.Length, "[\n" + string.Join("", items.Select(x => Sp(ind) + x + ",\n")) + Sp(lineInd) + "]");
                return true;
            }
        }
        return false;
    }

    bool WrapComment(int start, string line)
    {
        var ind = line.Length - line.TrimStart().Length;
        var t = line.TrimStart();
        var prefix = t.StartsWith("/// ") ? "/// " : t.StartsWith("// ") ? "// " : null;
        if (prefix == null) return false;
        var words = t[prefix.Length..].Split(' ');
        var lines = new List<string>(); var cur = new StringBuilder();
        foreach (var w in words)
        {
            if (cur.Length > 0 && ind + prefix.Length + cur.Length + 1 + w.Length > max) { lines.Add(cur.ToString()); cur.Clear(); }
            if (cur.Length > 0) cur.Append(' ');
            cur.Append(w);
        }
        if (cur.Length > 0) lines.Add(cur.ToString());
        if (lines.Count < 2) return false;
        Replace(start, line.Length, string.Join("\n", lines.Select(l => Sp(ind) + prefix + l)));
        return true;
    }

    /// <summary>"code; // note" on a long line: the note moves to its own line above the statement.</summary>
    bool HoistTrailingComment(int ls, int le)
    {
        var tok = root.FindToken(Math.Max(ls, le - 1));
        foreach (var tr in root.DescendantTrivia(TextSpan.FromBounds(ls, le)))
        {
            if (!tr.IsKind(SyntaxKind.SingleLineCommentTrivia) || tr.SpanStart < ls || tr.SpanStart >= le) continue;
            var before = text[ls..tr.SpanStart];
            if (before.Trim().Length == 0) return false;   // a comment line, not a trailing comment
            var stmt = tr.Token.Parent?.AncestorsAndSelf().FirstOrDefault(a => a is StatementSyntax or MemberDeclarationSyntax);
            if (stmt == null) return false;
            var at = LineStart(stmt.SpanStart);
            var ind = IndentAt(stmt.SpanStart);
            var comment = tr.ToString();
            // remove the comment (and the spaces before it), then add it above the statement
            var cutFrom = tr.SpanStart;
            while (cutFrom > ls && text[cutFrom - 1] == ' ') cutFrom--;
            text = text.Remove(cutFrom, tr.Span.End - cutFrom);
            text = text.Insert(at, Sp(ind) + comment + "\n");
            Edits++;
            Parse();
            return true;
        }
        return false;
    }

    /// <summary>A long line inside a multi-line SQL raw string: split at clauses, then at commas.</summary>
    bool TrySqlContentLine(int ls, int le)
    {
        var tok = root.FindToken(ls);
        var node = tok.Parent;
        var str = tok.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) ? tok.Text
            : node?.AncestorsAndSelf().OfType<InterpolatedStringExpressionSyntax>().FirstOrDefault()?.ToString();
        if (str == null) return false;
        var firstContent = str.Split('\n').Skip(1).FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        if (!SqlStart.IsMatch(firstContent) && !Regex.IsMatch(firstContent, @"^(UPDATE|INSERT|CREATE|WITH|DELETE)\b", RegexOptions.IgnoreCase)) return false;
        var line = text[ls..le];
        if (line.Contains("--")) return false;
        var ind = line.Length - line.TrimStart().Length;
        var body = line.TrimStart();
        var pieces = SplitSql(body, max - ind);
        if (pieces.Count < 2)
        {
            // clause words not found at the top level of this line: try commas one level in
            pieces = SplitAtCommas(body, max - ind);
        }
        if (pieces.Count < 2)
        {
            // last resort: break inside the first sub-select, before its FROM / WHERE / ORDER BY
            pieces = SplitInner(body, max - ind - 4);
            if (pieces.Count < 2) return false;
            var res = new StringBuilder(Sp(ind) + pieces[0]);
            foreach (var pc in pieces.Skip(1)) res.Append('\n').Append(Sp(ind + 4)).Append(pc);
            if (pieces.Any(x => x.Length >= body.Length)) return false;
            Replace(ls, le - ls, res.ToString());
            return true;
        }
        pieces = pieces.Where(x => x.Trim().Length > 0).ToList();
        if (pieces.Count < 2 || pieces.Any(x => x.TrimEnd().Length >= body.TrimEnd().Length)) return false;
        var cont = Regex.IsMatch(body, @"^SELECT\b", RegexOptions.IgnoreCase) ? 7 : 2;
        var outp = new StringBuilder(Sp(ind) + pieces[0]);
        foreach (var pc in pieces.Skip(1))
        {
            var isClause = Clauses.Any(c => pc.TrimStart().StartsWith(c + " ") || pc.TrimStart() == c);
            outp.Append('\n').Append(Sp(ind + (isClause && !pc.StartsWith("  ") ? 0 : pc.StartsWith("  ") ? 0 : cont))).Append(pc);
        }
        Replace(ls, le - ls, outp.ToString());
        return true;
    }

    static List<string> SplitInner(string s, int width)
    {
        var cuts = new List<int>(); int depth = 0, hole = 0; var q = false;
        var words = new[] { "FROM", "WHERE", "ORDER BY", "GROUP BY", "LEFT JOIN", "JOIN" };
        for (var i = 1; i < s.Length; i++)
        {
            var c = s[i];
            if (hole > 0) { if (c == '{') hole++; else if (c == '}') hole--; continue; }
            if (c == '{') { hole++; continue; }
            if (c == '\'') { q = !q; continue; }
            if (q) continue;
            if (c == '(') depth++; else if (c == ')') depth--;
            else if (depth >= 1 && s[i - 1] == ' ' && words.Any(w => string.Compare(s, i, w, 0, w.Length, StringComparison.Ordinal) == 0 && (i + w.Length >= s.Length || s[i + w.Length] == ' ')))
                if (!(s[i..].StartsWith("JOIN") && Regex.IsMatch(s[..i], @"(LEFT|INNER|CROSS)\s+$"))) cuts.Add(i);
        }
        if (cuts.Count == 0) return [s];
        var result = new List<string>(); var last = 0;
        var cur = 0;
        foreach (var at in cuts)
        {
            if (at - last <= width) { cur = at; continue; }
            if (cur > last) { result.Add(s[last..cur].TrimEnd()); last = cur; }
            cur = at;
        }
        if (s.Length - last > width && cur > last) { result.Add(s[last..cur].TrimEnd()); last = cur; }
        result.Add(s[last..].TrimEnd());
        return result;
    }

    static List<string> SplitAtCommas(string s, int width)
    {
        // allow breaking at commas whose depth equals the lowest depth reached on the line
        int depth = 0, hole = 0, minDepth = 0; var q = false;
        var depthAt = new int[s.Length];
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (hole > 0) { if (c == '{') hole++; else if (c == '}') hole--; depthAt[i] = int.MaxValue; continue; }
            if (c == '{') { hole++; depthAt[i] = int.MaxValue; continue; }
            if (c == '\'') q = !q;
            if (!q) { if (c == '(') depth++; else if (c == ')') { depth--; minDepth = Math.Min(minDepth, depth); } }
            depthAt[i] = q ? int.MaxValue : depth;
        }
        var cutDepth = Enumerable.Range(0, s.Length).Where(i => s[i] == ',' && depthAt[i] != int.MaxValue).Select(i => depthAt[i]).DefaultIfEmpty(int.MaxValue).Min();
        if (cutDepth == int.MaxValue) return [s];
        var result = new List<string>(); var cur = new StringBuilder();
        var last = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != ',' || depthAt[i] != cutDepth) continue;
            var piece = s[last..(i + 1)];
            if (cur.Length > 0 && cur.Length + piece.Length > width) { result.Add(cur.ToString().TrimEnd()); cur.Clear(); piece = piece.TrimStart(); }
            cur.Append(cur.Length == 0 ? piece.TrimStart() : piece);
            last = i + 1;
        }
        var rest = s[last..];
        if (cur.Length > 0 && cur.Length + rest.Length > width) { result.Add(cur.ToString().TrimEnd()); cur.Clear(); rest = rest.TrimStart(); }
        cur.Append(cur.Length == 0 ? rest.TrimStart() : rest);
        result.Add(cur.ToString().TrimEnd());
        return result;
    }

    // ------------------------------------------------------------------ strings
    static readonly Regex SqlStart = new(@"^\s*(SELECT|INSERT|UPDATE|DELETE|WITH)\b", RegexOptions.IgnoreCase);
    static readonly string[] Clauses =
    [
        "LEFT JOIN LATERAL", "LEFT JOIN", "INNER JOIN", "CROSS JOIN LATERAL", "CROSS JOIN", "FULL JOIN", "JOIN", "FROM", "WHERE",
        "GROUP BY", "ORDER BY", "HAVING", "UNION ALL", "UNION", "VALUES", "RETURNING", "ON CONFLICT", "LIMIT", "OFFSET", "SET", "AND", "OR",
    ];

    bool TrySql(SyntaxNode n)
    {
        string content; string prefix; int start, len;
        if (n is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression) && lit.Token.Text.StartsWith('"') && !lit.Token.Text.StartsWith("\"\"\""))
        {
            var raw = lit.Token.Text[1..^1];
            if (Regex.IsMatch(raw.Replace("\\\"", ""), @"\\")) return false;
            content = raw.Replace("\\\"", "\""); prefix = ""; start = lit.SpanStart; len = lit.Span.Length;
        }
        else if (n is InterpolatedStringExpressionSyntax istr && istr.StringStartToken.Text == "$\"")
        {
            var raw = text.Substring(istr.SpanStart + 2, istr.Span.Length - 3);
            if (raw.Contains("{{") || raw.Contains("}}")) return false;
            // backslashes only allowed as \" (inside the literal parts)
            foreach (var c in istr.Contents.OfType<InterpolatedStringTextSyntax>())
                if (Regex.IsMatch(c.TextToken.Text.Replace("\\\"", ""), @"\\")) return false;
            foreach (var h in istr.Contents.OfType<InterpolationSyntax>())
                if (h.ToString().Contains('"') || h.ToString().Contains('\\')) return false;
            content = raw.Replace("\\\"", "\""); prefix = "$"; start = istr.SpanStart; len = istr.Span.Length;
        }
        else return false;
        if (!SqlStart.IsMatch(content) || content.Contains("\"\"\"") || content.Contains('\n') || content.Length < 50) return false;
        if (content.StartsWith('"') || content.EndsWith('"') || content.StartsWith(' ') || content.EndsWith(' ')) return false;
        var ind = IndentAt(start) + 4;
        var lines = SplitSql(content, max - ind);
        var lit2 = prefix + "\"\"\"\n" + string.Join("\n", lines.Select(l => Sp(ind) + l)) + "\n" + Sp(ind) + "\"\"\"";
        Replace(start, len, lit2);
        return true;
    }

    static List<string> SplitSql(string sql, int width)
    {
        // break before top-level clauses (outside quotes, parentheses and {holes})
        var cuts = new List<(int at, bool indent)>();
        int depth = 0, hole = 0; var q = false;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (hole > 0) { if (c == '{') hole++; else if (c == '}') hole--; continue; }
            if (c == '{') { hole++; continue; }
            if (c == '\'') { q = !q; continue; }
            if (q) continue;
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0 && i > 0 && sql[i - 1] == ' ')
            {
                foreach (var k in Clauses)
                {
                    if (string.Compare(sql, i, k, 0, k.Length, StringComparison.Ordinal) != 0) continue;
                    var endOk = i + k.Length == sql.Length || !char.IsLetterOrDigit(sql[i + k.Length]) && sql[i + k.Length] != '_';
                    if (!endOk) continue;
                    // JOIN right after LEFT/INNER/CROSS is part of that clause
                    if (k == "JOIN" && Regex.IsMatch(sql[..i], @"(LEFT|INNER|CROSS|FULL|OUTER)\s+$")) break;
                    if (k == "SET" && !Regex.IsMatch(sql, @"^\s*UPDATE\b", RegexOptions.IgnoreCase)) break;
                    if (k == "SET" && Regex.IsMatch(sql[..i], @"\bDO UPDATE\s+$", RegexOptions.IgnoreCase) == false && Regex.IsMatch(sql[..i], @"\bSET\b")) break;
                    cuts.Add((i, k is "AND" or "OR"));
                    break;
                }
            }
        }
        var lines = new List<string>();
        var last = 0;
        foreach (var (at, indent) in cuts)
        {
            lines.Add(sql[last..at].TrimEnd());
            last = at;
            if (indent) lines.Add("\u0001");   // marker: next piece is indented
        }
        lines.Add(sql[last..].TrimEnd());
        var outp = new List<string>();
        var nextIndent = false;
        foreach (var l in lines)
        {
            if (l == "\u0001") { nextIndent = true; continue; }
            outp.Add((nextIndent ? "  " : "") + l);
            nextIndent = false;
        }
        // AND/OR only on their own line when the clause they belong to is long
        var merged = new List<string>();
        foreach (var l in outp)
        {
            if (l.StartsWith("  ") && merged.Count > 0 && merged[^1].Length + l.Length - 1 <= Math.Min(width, 100)) merged[^1] += " " + l.TrimStart();
            else merged.Add(l);
        }
        // still too wide: break at top-level commas
        var result = new List<string>();
        foreach (var l in merged)
        {
            if (l.Length <= width) { result.Add(l); continue; }
            var pieces = SplitTopLevel(l, ',');
            var cur = new StringBuilder();
            var lead = l.StartsWith("  ") ? "  " : "";
            foreach (var p in pieces)
            {
                if (cur.Length > 0 && cur.Length + p.Length + 1 > width) { result.Add(cur.ToString().TrimEnd()); cur.Clear().Append(lead + "  "); }
                cur.Append(cur.Length == 0 || cur.ToString().Trim().Length == 0 ? p.TrimStart() : p);
            }
            if (cur.Length > 0) result.Add(cur.ToString().TrimEnd());
        }
        return result.Where(r => r.Length > 0).ToList();
    }

    static List<string> SplitTopLevel(string s, char sep)
    {
        var parts = new List<string>(); int depth = 0, hole = 0, last = 0; var q = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (hole > 0) { if (c == '{') hole++; else if (c == '}') hole--; continue; }
            if (c == '{') { hole++; continue; }
            if (c == '\'') { q = !q; continue; }
            if (q) continue;
            if (c == '(') depth++; else if (c == ')') depth--;
            else if (c == sep && depth == 0) { parts.Add(s[last..(i + 1)]); last = i + 1; }
        }
        parts.Add(s[last..]);
        return parts;
    }

    bool TrySplitString(SyntaxNode n, int le)
    {
        if (n.Span.End <= n.SpanStart + 40) return false;
        string body; string open; int start = n.SpanStart, len = n.Span.Length;
        if (n is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression) && lit.Token.Text.StartsWith('"') && !lit.Token.Text.StartsWith("\"\"\""))
        { body = lit.Token.Text[1..^1]; open = "\""; }
        else if (n is InterpolatedStringExpressionSyntax istr && istr.StringStartToken.Text == "$\"" && !istr.Contents.OfType<InterpolationSyntax>().Any(h => h.ToString().Contains('"')))
        { body = text.Substring(start + 2, len - 3); open = "$\""; }
        else return false;
        var col = start - LineStart(start);
        var ind = IndentAt(start) + 4;
        var budget = max - Math.Max(col, ind) - 4;
        if (budget < 30) budget = max - ind - 4;
        // split at spaces outside {holes}
        var pieces = new List<string>(); var cur = new StringBuilder(); int hole = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            cur.Append(c);
            if (open == "$\"") { if (c == '{' && (i + 1 >= body.Length || body[i + 1] != '{')) hole++; else if (c == '}' && hole > 0) hole--; }
            if (c == ' ' && hole == 0 && cur.Length >= budget * 0.6 && !(i > 0 && body[i - 1] == '\\'))
            {
                // look ahead: cut here if the next word would pass the budget
                var next = body.IndexOf(' ', i + 1); if (next < 0) next = body.Length;
                if (cur.Length + (next - i) > budget) { pieces.Add(cur.ToString()); cur.Clear(); }
            }
        }
        if (cur.Length > 0) pieces.Add(cur.ToString());
        if (pieces.Count < 2) return false;
        string Lit(string p) => (open == "$\"" && p.Contains('{') ? "$\"" : "\"") + (open == "$\"" && !p.Contains('{') ? p.Replace("}}", "}").Replace("{{", "{") : p) + "\"";
        var joined = Lit(pieces[0]) + string.Concat(pieces.Skip(1).Select(p => "\n" + Sp(ind) + "+ " + Lit(p)));
        Replace(start, len, joined);
        return true;
    }

    // ------------------------------------------------------------------ raw strings: content lines line up under the statement
    void NormalizeRawStrings()
    {
        for (var guard = 0; guard < 5000; guard++)
        {
            var changed = false;
            foreach (var t in root.DescendantTokens())
            {
                var isRaw = t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken);
                var isIRaw = t.IsKind(SyntaxKind.InterpolatedMultiLineRawStringStartToken);
                if (!isRaw && !isIRaw) continue;
                var node = isRaw ? t.Parent! : t.Parent!;
                var span = isRaw ? t.Span : node.Span;
                var str = text.Substring(span.Start, span.Length);
                var lines = str.Split('\n');
                if (lines.Length < 3) continue;
                var openLineStart = LineStart(span.Start);
                var openAtLineStart = text[openLineStart..span.Start].Trim().Length == 0;
                var want = openAtLineStart ? span.Start - openLineStart : IndentAt(span.Start) + 4;
                var closing = lines[^1];
                var have = closing.Length - closing.TrimStart().Length;
                if (have == want) continue;
                var delta = want - have;
                var fixedStr = Shift(str, delta);
                text = text.Remove(span.Start, span.Length).Insert(span.Start, fixedStr);
                Parse();
                changed = true;
                break;
            }
            if (!changed) return;
        }
    }
}
