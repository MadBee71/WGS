using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WGS.Games;
using WGS.Models;

namespace WGS.Services;

/// <summary>
/// WindowsGSM plugins (namespace WindowsGSM.Plugins, built on WindowsGSM's own ServerConfig/ServerPath/SteamCMDAgent
/// classes) can't be compiled or run in WGS. This reads one without running any of its code and, when it is a plain
/// SteamCMD server (install through Steam, start one program with arguments), turns it into a WGS custom game:
/// Steam app, program, ports, player count, start arguments and how it is stopped. Plugins with an installer of their
/// own, or that start a different program (Java, a launcher), are explained instead of converted.
/// </summary>
public static class WindowsGsmPluginConverter
{
    public sealed class Result
    {
        public string PluginName { get; set; } = "";
        public string Author     { get; set; } = "";
        public string Version    { get; set; } = "";
        public string FullName   { get; set; } = "";
        /// <summary>WGS already has this game built in (same Steam app) — nothing to convert.</summary>
        public IGamePlugin? BuiltIn { get; set; }
        public CustomGameDefinition? Definition { get; set; }
        /// <summary>Why it can't be converted (Definition is null then).</summary>
        public string Reason { get; set; } = "";
        /// <summary>Things the owner should check in the converted game.</summary>
        public List<string> Notes { get; } = [];
    }

    /// <summary>True for source written for WindowsGSM rather than WGS.</summary>
    public static bool LooksLikeWindowsGsm(string source) =>
        Regex.IsMatch(source, @"namespace\s+WindowsGSM\.Plugins\b") ||
        Regex.IsMatch(source, @"using\s+WindowsGSM\.(Functions|GameServer)\b");

    /// <param name="checkBuiltIn">false only in tests: convert even when WGS has the game built in.</param>
    public static Result Analyze(string source, bool checkBuiltIn = true)
    {
        var r = new Result();
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var cls = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                      .FirstOrDefault(c => c.Members.OfType<FieldDeclarationSyntax>().Any(f => f.Declaration.Type.ToString() == "Plugin"))
                  ?? root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (cls == null) { r.Reason = "no plugin class was found in the file."; return r; }

        // Plugin details: public Plugin Plugin = new Plugin { name = ..., author = ..., version = ... }
        var details = cls.Members.OfType<FieldDeclarationSyntax>()
            .Where(f => f.Declaration.Type.ToString() == "Plugin")
            .SelectMany(f => f.Declaration.Variables)
            .Select(v => v.Initializer?.Value).OfType<ObjectCreationExpressionSyntax>()
            .FirstOrDefault()?.Initializer;
        string Detail(string key) => details?.Expressions.OfType<AssignmentExpressionSyntax>()
            .FirstOrDefault(a => a.Left.ToString() == key)?.Right is LiteralExpressionSyntax l ? l.Token.ValueText : "";
        r.PluginName = Detail("name") is { Length: > 0 } n ? n : cls.Identifier.Text;
        r.Author     = Detail("author");
        r.Version    = Detail("version");

        string? Member(string name) => ReadMember(cls, name);
        r.FullName = Member("FullName") ?? cls.Identifier.Text;

        var steamAgent = cls.BaseList?.Types.Any(t => t.Type.ToString().EndsWith("SteamCMDAgent")) == true;
        int.TryParse(Member("AppId"), out var appId);
        if (appId > 0 && checkBuiltIn)
        {
            r.BuiltIn = GameRegistry.All.FirstOrDefault(p => p is not CustomGamePlugin && p.SteamAppId == appId);
            if (r.BuiltIn != null) return r;
        }

        if (!steamAgent || appId <= 0)
        {
            r.Reason = "it installs the game with an installer of its own instead of through Steam, and that program code only runs inside WindowsGSM.";
            return r;
        }

        var startPath = Member("StartPath");
        if (string.IsNullOrWhiteSpace(startPath))
        {
            r.Reason = "the program the server is started with (StartPath) could not be read.";
            return r;
        }

        var start = cls.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.Text == "Start");
        if (start == null) { r.Reason = "it has no Start method."; return r; }

        var reader = new StartReader(cls, start, r.Notes,
            defaultMap: Member("Defaultmap") ?? "", additional: Member("Additional") ?? "", startPath: startPath);

        // The program that is started has to be the server itself (StartPath), not Java or a launcher.
        var fileName = start.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .FirstOrDefault(a => LastName(a.Left) == "FileName")?.Right;
        if (fileName != null && !reader.IsStartPath(fileName))
        {
            r.Reason = $"it starts a different program ({fileName}) instead of the server program {startPath}, and works that out in code only WindowsGSM runs.";
            return r;
        }

        var argsExpr = start.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .FirstOrDefault(a => LastName(a.Left) == "Arguments")?.Right;
        var arguments = argsExpr == null ? "" : reader.Arguments(argsExpr);

        int Int(string name, int fallback) => int.TryParse(Member(name), out var v) && v > 0 ? v : fallback;
        var port = Int("Port", 27015);
        var gameId = "wgsm_" + Regex.Replace(cls.Identifier.Text.ToLowerInvariant(), "[^a-z0-9]+", "_");
        var name = Regex.Replace(r.FullName, @"\s+Dedicated Server$", "", RegexOptions.IgnoreCase).Trim();

        var (stopCommand, ctrlC) = ReadStop(cls);
        r.Definition = new CustomGameDefinition
        {
            GameId            = gameId,
            GameName          = name.Length > 0 ? name : cls.Identifier.Text,
            Description       = $"Converted from the WindowsGSM plugin {r.PluginName}" +
                                (r.Author.Length > 0 ? $" by {r.Author}" : "") + (r.Version.Length > 0 ? $" (v{r.Version})" : "") + ".",
            Category          = "Other",
            Executable        = Regex.Replace(startPath.Replace('/', '\\'), @"\\{2,}", @"\"),
            SteamAppId        = appId,
            DefaultPort       = port,
            DefaultQueryPort  = Int("QueryPort", port + 1),
            DefaultMaxPlayers = Int("Maxplayers", 16),
            RequiresSteamLogin = ReadBool(cls, "loginAnonymous") == false,
            StartArguments    = arguments,
            StopCommand       = stopCommand,
            UseCtrlCStop      = ctrlC,
            ImportedFrom      = r.PluginName,
        };
        var additional = Member("Additional") ?? "";
        if (additional.Trim().Length > 0 && arguments.Contains(additional.Trim()))
            r.Notes.Add($"The plugin's default extra parameters are part of the start arguments: {additional.Trim()} — check them, they can hold sample passwords.");
        if (arguments.Contains("{ip}"))
            r.Notes.Add("{ip} is the server's IP setting in WGS (0.0.0.0 = every address of this computer); WindowsGSM filled in the computer's own address.");
        if (argsExpr == null) r.Notes.Add("No start arguments were found — the server starts with none (plus Custom arguments).");
        if (!ctrlC && string.IsNullOrEmpty(stopCommand)) r.Notes.Add("No clean stop was found in the plugin — Stop ends the server process.");
        if (r.Definition.RequiresSteamLogin) r.Notes.Add("The plugin downloads the game with a Steam account (not anonymously) — enter one in Settings.");
        return r;
    }

    // ── members ──────────────────────────────────────────────────────────────

    /// <summary>A field, a property with an initializer, or an expression-bodied property: its value when it is plain text or a number.</summary>
    private static string? ReadMember(ClassDeclarationSyntax cls, string name)
    {
        ExpressionSyntax? expr = null;
        foreach (var m in cls.Members)
        {
            if (m is FieldDeclarationSyntax f)
                expr ??= f.Declaration.Variables.FirstOrDefault(v => v.Identifier.Text == name)?.Initializer?.Value;
            else if (m is PropertyDeclarationSyntax p && p.Identifier.Text == name)
                expr ??= p.ExpressionBody?.Expression ?? p.Initializer?.Value ??
                         p.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword))?
                          .DescendantNodes().OfType<ReturnStatementSyntax>().FirstOrDefault()?.Expression ??
                         p.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword))?.ExpressionBody?.Expression;
        }
        return expr is LiteralExpressionSyntax lit ? lit.Token.ValueText : null;
    }

    private static bool? ReadBool(ClassDeclarationSyntax cls, string name)
    {
        foreach (var m in cls.Members)
        {
            ExpressionSyntax? e = m switch
            {
                PropertyDeclarationSyntax p when p.Identifier.Text == name => p.ExpressionBody?.Expression ?? p.Initializer?.Value,
                FieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault(v => v.Identifier.Text == name)?.Initializer?.Value,
                _ => null,
            };
            if (e != null) return e.IsKind(SyntaxKind.TrueLiteralExpression) ? true : e.IsKind(SyntaxKind.FalseLiteralExpression) ? false : null;
        }
        return null;
    }

    /// <summary>Stop(Process p): Ctrl+C ("^c") or a console command sent to the server; nothing found = the process is ended.</summary>
    private static (string command, bool ctrlC) ReadStop(ClassDeclarationSyntax cls)
    {
        var stop = cls.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.Text == "Stop");
        if (stop == null) return ("", false);
        foreach (var call in stop.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var called = LastName(call.Expression);
            if (called is not ("SendWaitToMainWindow" or "SendMessageToMainWindow" or "WriteLine" or "WriteLineAsync" or "Write")) continue;
            if (call.ArgumentList.Arguments.FirstOrDefault()?.Expression is not LiteralExpressionSyntax lit) continue;
            var text = lit.Token.ValueText.Replace("{ENTER}", "", StringComparison.OrdinalIgnoreCase).Replace("{enter}", "").Trim();
            if (text.Equals("^c", StringComparison.OrdinalIgnoreCase)) return ("", true);
            if (text.Length > 0) return (text, false);
        }
        return ("", false);
    }

    private static string LastName(ExpressionSyntax e) => e switch
    {
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
        IdentifierNameSyntax id         => id.Identifier.Text,
        _ => "",
    };

    // ── start arguments ──────────────────────────────────────────────────────

    /// <summary>Turns the expression the plugin builds its start arguments from into a WGS argument template:
    /// WindowsGSM's per-server values become {port} {queryport} {maxplayers} {name} {ip} {dir}; parts it can't read
    /// are left out and listed in the notes.</summary>
    private sealed class StartReader(ClassDeclarationSyntax cls, MethodDeclarationSyntax start, List<string> notes,
                                     string defaultMap, string additional, string startPath)
    {
        private int _depth;

        public bool IsStartPath(ExpressionSyntax e)
        {
            var text = Text(e, quiet: true);
            return text != null && text.Replace('/', '\\').EndsWith(startPath.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
        }

        public string Arguments(ExpressionSyntax expr)
        {
            var text = Text(expr, quiet: false) ?? "";
            return Regex.Replace(text, @"[ \t]+", " ").Trim();
        }

        private string? Text(ExpressionSyntax e, bool quiet)
        {
            if (++_depth > 40) { _depth--; return null; }
            try { return TextCore(e, quiet); }
            finally { _depth--; }
        }

        private string? TextCore(ExpressionSyntax e, bool quiet)
        {
            switch (e)
            {
                case ParenthesizedExpressionSyntax p:
                    return Text(p.Expression, quiet);
                case LiteralExpressionSyntax lit:
                    return lit.Token.ValueText;
                case MemberAccessExpressionSyntax sm when sm.ToString() is "string.Empty" or "String.Empty":
                    return "";
                case ConditionalExpressionSyntax ce:
                {
                    var v = Condition(ce.Condition);
                    if (v != null) return Text(v.Value ? ce.WhenTrue : ce.WhenFalse, quiet);
                    // Can't tell: keep the branch that adds something, and say so.
                    var t = Text(ce.WhenTrue, true);
                    var branch = string.IsNullOrEmpty(t) ? ce.WhenFalse : ce.WhenTrue;
                    if (!quiet) notes.Add($"Only added when \"{Short(ce.Condition.ToString())}\" in the plugin — included here, check it.");
                    return Text(branch, quiet);
                }
                case InterpolatedStringExpressionSyntax s:
                {
                    var sb = new StringBuilder();
                    foreach (var c in s.Contents)
                    {
                        if (c is InterpolatedStringTextSyntax t) sb.Append(t.TextToken.ValueText);
                        else if (c is InterpolationSyntax i) sb.Append(Text(i.Expression, quiet) ?? Unknown(i.Expression, quiet));
                    }
                    return sb.ToString();
                }
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression):
                    return (Text(b.Left, quiet) ?? Unknown(b.Left, quiet)) + (Text(b.Right, quiet) ?? Unknown(b.Right, quiet));
                case InvocationExpressionSyntax call when LastName(call.Expression) == "ToString" && call.Expression is MemberAccessExpressionSyntax ma:
                    return Built(ma.Expression, quiet) ?? Text(ma.Expression, quiet);
                case InvocationExpressionSyntax call when LastName(call.Expression) is "GetServersServerFiles" or "Combine":
                {
                    // ServerPath.GetServersServerFiles(serverData.ServerID, "a", "b") -> {dir}\a\b
                    var parts = new List<string>();
                    foreach (var a in call.ArgumentList.Arguments)
                    {
                        if (LastName(a.Expression) == "ServerID") { parts.Add("{dir}"); continue; }
                        if (LastName(a.Expression) == "StartPath") { parts.Add(startPath); continue; }
                        var t = Text(a.Expression, quiet);
                        if (t == null) return null;
                        parts.Add(t);
                    }
                    return string.Join("\\", parts.Where(p => p.Length > 0));
                }
                case MemberAccessExpressionSyntax or IdentifierNameSyntax:
                    return Value(e, quiet);
                default:
                    return null;
            }
        }

        /// <summary>WindowsGSM's per-server values, the plugin's own fields and constants, and local variables of Start.</summary>
        private string? Value(ExpressionSyntax e, bool quiet)
        {
            var name = LastName(e);
            var owner = e is MemberAccessExpressionSyntax ma ? ma.Expression.ToString() : "";
            var fromServerData = owner.Contains("serverData", StringComparison.OrdinalIgnoreCase);
            if (fromServerData || e is IdentifierNameSyntax)
            {
                switch (name)
                {
                    case "ServerPort":      return "{port}";
                    case "ServerQueryPort": return "{queryport}";
                    case "ServerMaxPlayer": return "{maxplayers}";
                    case "ServerIP":        return "{ip}";
                    case "ServerMap":       return defaultMap;
                    case "ServerParam":     return additional;
                    case "ServerName" when fromServerData: return "{name}";
                    case "ServerGSLT":
                        if (!quiet) notes.Add("The plugin passes a Steam game server token (GSLT); WGS has no field for it — add it to Custom arguments if the game needs one.");
                        return "";
                }
                if (fromServerData) return null;
            }

            if (owner.Length > 0 && owner != "this" && owner != "base") return null;
            if (name == "StartPath") return "{dir}\\" + startPath;
            var local = LocalValue(name, quiet);
            if (local != null) return local;
            return ReadMember(cls, name);
        }

        /// <summary>A local variable of Start: its initial value followed by every "x += ..." in order.</summary>
        private string? LocalValue(string name, bool quiet)
        {
            var decl = start.DescendantNodes().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Identifier.Text == name);
            if (decl == null) return null;
            if (decl.Initializer?.Value is ObjectCreationExpressionSyntax oc && oc.Type.ToString().EndsWith("StringBuilder"))
                return Built(SyntaxFactory.IdentifierName(name), quiet);
            // The program check looks at the first value only: a later "x = ..." is typically a fallback
            // used when the first program is missing (RePoly's backup wrapper).
            if (quiet) return decl.Initializer == null ? null : Text(decl.Initializer.Value, quiet);
            var sb = new StringBuilder(decl.Initializer == null ? "" : Text(decl.Initializer.Value, quiet) ?? Unknown(decl.Initializer.Value, quiet));
            foreach (var a in start.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                         .Where(a => a.Left.ToString() == name && a.SpanStart > decl.SpanStart).OrderBy(a => a.SpanStart))
            {
                if (!Included(a, quiet)) continue;
                if (a.IsKind(SyntaxKind.SimpleAssignmentExpression)) sb.Clear();
                else if (!a.IsKind(SyntaxKind.AddAssignmentExpression)) continue;
                sb.Append(Text(a.Right, quiet) ?? Unknown(a.Right, quiet));
            }
            return sb.ToString();
        }

        /// <summary>A StringBuilder of Start: everything appended to it, in order.</summary>
        private string? Built(ExpressionSyntax target, bool quiet)
        {
            var name = target.ToString();
            var decl = start.DescendantNodes().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Identifier.Text == name);
            if (decl?.Initializer?.Value is not ObjectCreationExpressionSyntax oc || !oc.Type.ToString().EndsWith("StringBuilder")) return null;
            var sb = new StringBuilder();
            if (oc.ArgumentList?.Arguments.FirstOrDefault() is { } first) sb.Append(Text(first.Expression, quiet) ?? "");
            foreach (var call in start.DescendantNodes().OfType<InvocationExpressionSyntax>()
                         .Where(c => c.Expression is MemberAccessExpressionSyntax m && m.Expression.ToString() == name
                                     && m.Name.Identifier.Text is "Append" or "AppendLine")
                         .OrderBy(c => c.SpanStart))
            {
                if (!Included(call, quiet)) continue;
                var arg = call.ArgumentList.Arguments.FirstOrDefault()?.Expression;
                if (arg != null) sb.Append(Text(arg, quiet) ?? Unknown(arg, quiet));
                if (((MemberAccessExpressionSyntax)call.Expression).Name.Identifier.Text == "AppendLine") sb.Append(' ');
            }
            return sb.ToString();
        }

        /// <summary>Whether a piece the plugin adds inside an if/else ends up in the arguments. Conditions WGS can
        /// answer (see <see cref="Condition"/>) decide; any other condition includes the piece and adds a note.</summary>
        private bool Included(SyntaxNode node, bool quiet)
        {
            SyntaxNode child = node;
            foreach (var a in node.Ancestors().TakeWhile(a => a != start))
            {
                if (a is IfStatementSyntax ifs)
                {
                    var inElse = ifs.Else != null && ifs.Else.Span.Contains(child.Span);
                    var value = Condition(ifs.Condition);
                    if (value == null)
                    {
                        if (!quiet) notes.Add($"Only added when \"{Short(ifs.Condition.ToString())}\" in the plugin — included here, check it.");
                    }
                    else if (value.Value == inElse) return false;
                }
                child = a;
            }
            return true;
        }

        /// <summary>Conditions with a known answer in WGS: every server has a port, query port, player count, name and
        /// address; there is no GSLT; the map and the extra parameters are the plugin's defaults; the plugin's own
        /// true/false fields. Null = can't tell.</summary>
        private bool? Condition(ExpressionSyntax c)
        {
            switch (c)
            {
                case ParenthesizedExpressionSyntax p: return Condition(p.Expression);
                case PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression):
                    return Condition(u.Operand) is { } v ? !v : null;
                case InvocationExpressionSyntax call when LastName(call.Expression) is "IsNullOrWhiteSpace" or "IsNullOrEmpty":
                {
                    var arg = call.ArgumentList.Arguments.FirstOrDefault()?.Expression;
                    if (arg is not MemberAccessExpressionSyntax ma || !ma.Expression.ToString().Contains("serverData", StringComparison.OrdinalIgnoreCase))
                        return null;
                    return ma.Name.Identifier.Text switch
                    {
                        "ServerPort" or "ServerQueryPort" or "ServerMaxPlayer" or "ServerName" or "ServerIP" => false,
                        "ServerGSLT"  => true,
                        "ServerMap"   => string.IsNullOrWhiteSpace(defaultMap),
                        "ServerParam" => string.IsNullOrWhiteSpace(additional),
                        _ => null,
                    };
                }
                case IdentifierNameSyntax id:
                    return ReadBool(cls, id.Identifier.Text);
                default:
                    return null;
            }
        }

        private string Unknown(ExpressionSyntax e, bool quiet)
        {
            if (!quiet) notes.Add($"Could not read \"{Short(e.ToString())}\" from the plugin — left out of the start arguments.");
            return "";
        }

        private static string Short(string s)
        {
            s = Regex.Replace(s, @"\s+", " ");
            return s.Length > 80 ? s[..77] + "..." : s;
        }
    }
}
