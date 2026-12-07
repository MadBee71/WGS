using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using WGS.Models;

namespace WGS.Services;

/// <summary>
/// Lightweight embedded HTTP server exposing a REST API + single-page UI.
/// Uses HttpListener (no ASP.NET Core dependency).
/// </summary>
public class WebApiService : IDisposable
{
    private HttpListener?  _listener;
    private CancellationTokenSource? _cts;
    private Task?          _serverTask;
    private readonly Dictionary<string, DateTime> _lastPublicWake = new();
    private static readonly TimeSpan PublicWakeCooldown = TimeSpan.FromSeconds(60);

    // Failed dashboard logins per client address and per username (see LoginGuard).
    private readonly LoginGuard _loginGuard = new();

    public bool   IsRunning   { get; private set; }
    public int    Port        { get; private set; } = 8765;
    // Fallback single-token (used when UserService is not available)
    public string Token       { get; private set; } = Guid.NewGuid().ToString("N");
    // Not tied to any WgsUser, so it's tracked separately from UserService's per-user last_login.
    public DateTime? ApiTokenLastUsed { get; private set; }

    // Injected for user management
    public UserService? Users { get; set; }

    // Callbacks wired by MainViewModel
    public Func<IEnumerable<GameServer>>?                   GetServers    { get; set; }
    /// <summary>The server's tick rate (game web API or the server's own log output); null = no reading.</summary>
    public Func<GameServer, Task<Games.TickRate?>>?         GetTickRate   { get; set; }
    public Func<string, Task>?                              StartServer   { get; set; }
    public Func<string, Task>?                              StopServer    { get; set; }
    /// <summary>Force-kills the process (distinct from a graceful Stop) — IServerBackend.KillAsync.</summary>
    public Func<string, Task>?                              KillServer    { get; set; }
    public Func<string, Task>?                              RestartServer { get; set; }
    public Func<string, Task>?                              UpdateServer  { get; set; }
    public Func<string, Task>?                              ValidateServer { get; set; }
    public Func<string, Task>?                              BackupServer  { get; set; }
    public Func<string, string, Task>?                      SendCmd       { get; set; }
    public Func<SystemMetrics>?                             GetMetrics    { get; set; }
    public Func<(double inKbs, double outKbs)>?             GetNetwork    { get; set; }
    /// <summary>Returns log lines for a server starting at the given offset index.</summary>
    public Func<string, int, (List<string> lines, List<string> types, int nextOffset)>? GetLog { get; set; }
    /// <summary>Returns uptime string for a running server, or null.</summary>
    public Func<string, string?>? GetUptime { get; set; }
    /// <summary>Returns online player list for a server (name, steamId, ping, connectedSeconds).</summary>
    public Func<string, IEnumerable<Models.OnlinePlayer>>? GetOnlinePlayers { get; set; }
    /// <summary>Returns list of backup entries for a server.</summary>
    public Func<string, IEnumerable<(string fileName, string sizeText, DateTime createdAt)>>? GetBackups { get; set; }
    /// <summary>Restores a backup by filename for a server. Returns error message or null on success.</summary>
    public Func<string, string, Task<string?>>? RestoreBackup { get; set; }
    /// <summary>(sourceServerId, backupFileName, targetServerId) → error text or null.</summary>
    public Func<string, string, string, Task<string?>>? RestoreBackupAsNew { get; set; }
    public Func<string, int, IEnumerable<(DateTime time, double cpu, long memMb)>>? GetPerfSamples { get; set; }
    /// <summary>Save a note for a server. Returns error or null on success.</summary>
    public Func<string, string, Task<string?>>? SaveNote { get; set; }
    /// <summary>Returns all scheduled tasks.</summary>
    public Func<IEnumerable<ScheduledTask>>? GetScheduledTasks { get; set; }
    /// <summary>Manually trigger a scheduled task by id. Returns error or null on success.</summary>
    public Func<string, Task<string?>>? RunScheduledTask { get; set; }
    /// <summary>Returns all log lines for a server (for download).</summary>
    public Func<string, IEnumerable<string>>? GetFullLog { get; set; }

    // ═══════════════════════════════════════════════════════════════════════════
    // Remote-backend surface — delegates backing the routes RemoteServerBackend
    // (Services/RemoteServerBackend.cs) calls to implement IServerBackend over HTTP.
    // Wired externally, same as everything above. Not yet wired by MainViewModel —
    // that's a later integration step; these routes 404-safe (Invoke?.()) until then.
    // ═══════════════════════════════════════════════════════════════════════════

    // ── Config file editor ───────────────────────────────────────────────────
    public Func<string, Task<List<ConfigFileEntry>>>?              GetConfigFiles       { get; set; }
    /// <summary>(serverId, filePath) — filePath is ConfigFileEntry.Path.</summary>
    public Func<string, string, Task<string>>?                     ReadConfigFile       { get; set; }
    /// <summary>(serverId, filePath, content). Returns error message or null on success.</summary>
    public Func<string, string, string, Task<string?>>?            SaveConfigFile       { get; set; }
    /// <summary>(serverId, filePath) — snapshots for that config file.</summary>
    public Func<string, string, Task<List<ConfigSnapshot>>>?       GetConfigSnapshots   { get; set; }
    /// <summary>(serverId, snapshotFilePath = ConfigSnapshot.FilePath). Returns error or null.</summary>
    public Func<string, string, Task<string?>>?                    RestoreConfigSnapshot { get; set; }

    // ── Config presets ───────────────────────────────────────────────────────
    /// <summary>(serverId, configFile relative path, key/value pairs). Returns backup path, or null on failure.</summary>
    public Func<string, string, Dictionary<string, string>, Task<string?>>? ApplyPreset { get; set; }

    // ── Mod frameworks (Oxide/Paper/Spigot/Purpur/Fabric/Forge/Vanilla) ─────────
    /// <summary>(serverId, framework). Blocks until install finishes. Returns error or null.</summary>
    public Func<string, string, Task<string?>>?                    InstallModFramework  { get; set; }

    // ── Thunderstore mods ───────────────────────────────────────────────────
    public Func<string, bool, Task<List<ThunderstoreMod>>>?        GetThunderstoreMods  { get; set; }
    /// <summary>(serverId, action: install|uninstall|toggle|update, value, enabled) → lines for the user.</summary>
    public Func<string, string, string, bool, Task<List<string>>>? ThunderstoreAction   { get; set; }

    // ── SourceMod plugin manager ─────────────────────────────────────────────
    public Func<string, Task<(List<SourceModPlugin> active, List<SourceModPlugin> disabled)>>? GetSourceModPlugins { get; set; }
    public Func<string, string, bool, Task>?                       SetSourceModPluginEnabled { get; set; }

    // ── Steam Workshop ───────────────────────────────────────────────────────
    public Func<string, Task<List<WorkshopMod>>>?                  GetWorkshopMods      { get; set; }
    public Func<string, string, Task<List<WorkshopItem>>>?         SearchWorkshop       { get; set; }
    /// <summary>Blocks until install finishes. Returns error or null.</summary>
    public Func<string, ulong, Task<string?>>?                     InstallWorkshopItem  { get; set; }
    public Func<string, ulong, Task<string?>>?                     UninstallWorkshopItem { get; set; }
    public Func<string, ulong, bool, Task<string?>>?                SetWorkshopModEnabled { get; set; }
    public Func<string, Task<List<WorkshopMod>>>?                  CheckOutdatedMods    { get; set; }
    /// <summary>modIds == null → update all mods for the server. Blocks until done.</summary>
    public Func<string, List<ulong>?, Task<string?>>?              UpdateWorkshopMods   { get; set; }

    // ── Cleanup ──────────────────────────────────────────────────────────────
    public Func<string, Task<List<string>>>?                       CleanupJunkFiles     { get; set; }

    // ── Templates — global, keyed by ServerTemplate.Id (see TemplateService: templates
    // are NOT per-server, they're per-GameId; SaveAsTemplate only reads the source server
    // to seed the new template's fields) ────────────────────────────────────────
    /// <summary>(serverId, name, category, tags) — creates a new template from that server's current settings.</summary>
    public Func<string, string, string, string, List<string>, Task>? SaveAsTemplate     { get; set; }
    /// <summary>(serverId, templateId) — applies an existing template's settings onto that server. Returns error or null.</summary>
    public Func<string, string, Task<string?>>?                    ApplyTemplate        { get; set; }
    /// <summary>(templateId) — returns the cloned template, or null if templateId was not found.</summary>
    public Func<string, Task<ServerTemplate?>>?                    CloneTemplate        { get; set; }
    /// <summary>(templateId). Returns error or null.</summary>
    public Func<string, Task<string?>>?                            DeleteTemplate       { get; set; }

    // ── Scheduled tasks (list + run-now already existed above) ──────────────────
    public Func<ScheduledTask, Task>?                               AddScheduledTask     { get; set; }
    /// <summary>(taskId). Returns error or null.</summary>
    public Func<string, Task<string?>>?                             RemoveScheduledTask  { get; set; }

    // ── Quick commands / log-watch rules (persisted on the GameServer model — the
    // backend owner is the sole writer of servers.json for these) ────────────────
    public Func<string, QuickCommand, Task>?                        AddQuickCommand      { get; set; }
    public Func<string, QuickCommand, Task>?                        RemoveQuickCommand   { get; set; }
    public Func<string, Models.LogWatchRule, Task>?                 AddLogWatchRule      { get; set; }
    public Func<string, Models.LogWatchRule, Task>?                 RemoveLogWatchRule   { get; set; }

    // ── Backups — detailed create/delete/cleanup. GetBackups (list), RestoreBackup, and
    // the "backup" action route already existed above; these three fill the rest of
    // IServerBackend's backup surface (CreateBackupAsync needs the full created entry,
    // DeleteBackupAsync/CleanupBackupsAsync had no route at all). ────────────────────
    public record BackupDetail(string FilePath, string FileName, string ServerName,
        DateTime CreatedAt, long SizeBytes, bool IsIncremental, string BaseFilePath);
    public Func<string, Task<BackupDetail?>>?                       CreateBackupDetailed { get; set; }
    /// <summary>(serverId, fileName). Returns error or null.</summary>
    public Func<string, string, Task<string?>>?                     DeleteBackup         { get; set; }
    public Func<string, Task<List<BackupDetail>>>?                  CleanupBackups       { get; set; }

    // ── FiveM/RedM build-channel choice (remote install pause) ─────────────────────
    // Used by LocalServerBackend.InstallFromManualDownloadAsync when running headless under
    // WGS.ServiceHost (no WPF to show Views.BuildChannelDialog from) — wired via
    // LocalServerBackend.RegisterBuildChannelChoice in Worker.cs. RemoteServerBackend's three
    // interface methods poll/submit against the GET/POST .../install/build-channel routes below.
    public class PendingBuildChannelChoice
    {
        public string Recommended { get; set; } = "";
        public string Latest      { get; set; } = "";
        public TaskCompletionSource<bool> Resolution { get; } = new();
    }
    private readonly ConcurrentDictionary<string, PendingBuildChannelChoice> _pendingBuildChoices = new();

    /// <summary>Called by LocalServerBackend when it needs a build-channel decision and has no WPF
    /// dialog available: registers the pending choice and returns once SubmitBuildChannelChoice
    /// is called for this server (via the POST route below, or RemoteServerBackend for master/slave).</summary>
    public Task<bool> RegisterPendingBuildChannelChoice(string serverId, string recommended, string latest)
    {
        var entry = new PendingBuildChannelChoice { Recommended = recommended, Latest = latest };
        _pendingBuildChoices[serverId] = entry;
        return entry.Resolution.Task;
    }

    /// <summary>True when listener bound to all interfaces (reachable from network); false = localhost only.</summary>
    public bool BoundToAllInterfaces { get; private set; }

    /// <summary>True when the web dashboard and full REST API are enabled. False = slave-only mode (master/slave comms still work).</summary>
    public bool DashboardEnabled { get; set; } = false;

    public void Start(int port, string token)
    {
        Stop();
        Port  = port;
        Token = token;

        // Ensure Windows Firewall allows inbound traffic on this port
        AddFirewallRule(port);

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://+:{port}/");
        try
        {
            _listener.Start();
            BoundToAllInterfaces = true;
        }
        catch (HttpListenerException)
        {
            // Try to register the URL ACL so non-admin processes can bind to all interfaces
            RegisterUrlAcl(port);

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://+:{port}/");
            try
            {
                _listener.Start();
                BoundToAllInterfaces = true;
            }
            catch
            {
                // Still failing — fall back to localhost only
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();
                BoundToAllInterfaces = false;
            }
        }

        _cts        = new CancellationTokenSource();
        _serverTask = Task.Run(() => ListenLoop(_cts.Token));
        IsRunning   = true;
    }

    private static void AddFirewallRule(int port)
    {
        try
        {
            var name = $"WGS Web API port {port}";
            // Remove old rule first (ignore errors), then add fresh
            RunNetsh($"advfirewall firewall delete rule name=\"{name}\"");
            RunNetsh($"advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol=TCP localport={port}");
        }
        catch { }
    }

    private static void RegisterUrlAcl(int port)
    {
        // "Everyone" is localized on non-English Windows — try English first,
        // then the built-in SID-backed alias that netsh accepts on all locales.
        foreach (var user in new[] { "Everyone", "\\Everyone", "NT AUTHORITY\\Authenticated Users" })
        {
            try
            {
                RunNetsh($"http add urlacl url=http://+:{port}/ user=\"{user}\"");
                return; // stop on first success
            }
            catch { }
        }
    }

    private static void RunNetsh(string args)
    {
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("netsh", args)
        {
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
        });
        proc?.WaitForExit(4000);
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        IsRunning = false;
    }

    private async Task ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener!.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => HandleRequest(ctx), ct)
                    .ContinueWith(t => Console.WriteLine($"[WGS] API request error: {t.Exception?.InnerException?.Message}"),
                        TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private async Task HandleRequest(HttpListenerContext ctx)
    {
        var req  = ctx.Request;
        var resp = ctx.Response;
        resp.Headers["Access-Control-Allow-Origin"]  = "*";
        resp.Headers["Access-Control-Allow-Methods"] = "GET,POST,OPTIONS";
        resp.Headers["Access-Control-Allow-Headers"] = "Authorization,Content-Type";

        if (req.HttpMethod == "OPTIONS") { resp.StatusCode = 204; resp.Close(); return; }

        var path = req.Url?.AbsolutePath.TrimEnd('/') ?? "/";

        if (req.HttpMethod == "GET" && path == "/favicon.ico")
        {
            await SendLogoAsync(resp);
            return;
        }

        // Serve UI page — only when dashboard is explicitly enabled
        if (path == "" || path == "/" || path == "/ui")
        {
            if (!DashboardEnabled)
            {
                resp.StatusCode = 403;
                await SendHtml(resp, "<html><body style='font-family:sans-serif;background:#0d1117;color:#8b949e;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><p>Web dashboard is disabled. Enable it in WGS Settings → Web Remote Control.</p></body></html>");
                return;
            }
            await SendHtml(resp, BuildUiHtml());
            return;
        }

        // Public, read-only, shareable status page — no auth token needed (no controls on it),
        // gated by the same DashboardEnabled flag since it's the same "I want this exposed" choice.
        var statusMatch = System.Text.RegularExpressions.Regex.Match(path, @"^/status/([^/]+)$");
        if (req.HttpMethod == "GET" && statusMatch.Success)
        {
            if (!DashboardEnabled) { resp.StatusCode = 403; resp.Close(); return; }
            var srv = GetServers?.Invoke().FirstOrDefault(s => s.Id == statusMatch.Groups[1].Value);
            if (srv == null) { resp.StatusCode = 404; await SendHtml(resp, "<html><body style='background:#0d1117;color:#8b949e;font-family:sans-serif'>Server not found.</body></html>"); return; }
            await SendHtml(resp, BuildStatusHtml(srv));
            return;
        }

        // Public "wake server" trigger from the status page — no auth, but gated by the
        // server's own WakeOnDemand opt-in flag, only works while stopped, and rate-limited
        // per server so the unauthenticated link can't be used to spam start/stop.
        var wakeMatch = System.Text.RegularExpressions.Regex.Match(path, @"^/status/([^/]+)/wake$");
        if (req.HttpMethod == "POST" && wakeMatch.Success)
        {
            if (!DashboardEnabled) { resp.StatusCode = 403; await SendJson(resp, new { error = "Disabled" }); return; }
            var id  = wakeMatch.Groups[1].Value;
            var srv = GetServers?.Invoke().FirstOrDefault(s => s.Id == id);
            if (srv == null) { resp.StatusCode = 404; await SendJson(resp, new { error = "Not found" }); return; }
            if (!srv.WakeOnDemand) { resp.StatusCode = 403; await SendJson(resp, new { error = "Wake on demand is not enabled for this server" }); return; }
            if (srv.Status != ServerStatus.Stopped) { await SendJson(resp, new { ok = true, alreadyRunning = true }); return; }

            bool tooSoon;
            lock (_lastPublicWake)
            {
                tooSoon = _lastPublicWake.TryGetValue(id, out var last) && DateTime.UtcNow - last < PublicWakeCooldown;
                if (!tooSoon) _lastPublicWake[id] = DateTime.UtcNow;
            }
            if (tooSoon)
            {
                resp.StatusCode = 429;
                await SendJson(resp, new { error = "Please wait a moment before trying again" });
                return;
            }

            await (StartServer?.Invoke(id) ?? Task.CompletedTask);
            await SendJson(resp, new { ok = true });
            return;
        }

        // POST /api/login  body: { username, password }  — issues a token, no auth required (that's
        // the point: this is how a dashboard user gets one in the first place).
        if (req.HttpMethod == "POST" && path == "/api/login")
        {
            var address = LoginGuard.ClientAddress(req);
            JsonDocument loginDoc;
            try { loginDoc = await ParseBodyAsync(req); }
            catch { resp.StatusCode = 400; await SendJson(resp, new { error = "Invalid request" }); return; }
            using (loginDoc)
            {
                var username = loginDoc.RootElement.TryGetProperty("username", out var u) ? u.GetString() ?? "" : "";
                var password = loginDoc.RootElement.TryGetProperty("password", out var p) ? p.GetString() ?? "" : "";
                var code     = loginDoc.RootElement.TryGetProperty("code",     out var c) ? c.GetString() ?? "" : "";

                if (await RefuseIfBlockedAsync(resp, address, username)) return;
                if (Users == null) { resp.StatusCode = 401; await SendJson(resp, new { error = "Invalid username or password" }); return; }

                var outcome = Users.Login(username, password, code, address, out var loggedInUser);
                switch (outcome)
                {
                    case LoginOutcome.Ok when loggedInUser != null:
                        _loginGuard.RecordSuccess(address, username);
                        await SendJson(resp, new { token = loggedInUser.Token, username = loggedInUser.Username, role = loggedInUser.RoleLabel });
                        return;
                    case LoginOutcome.NeedCode:
                        // The password was right; nothing is counted as a failure yet.
                        resp.StatusCode = 401;
                        await SendJson(resp, new { error = "Enter the code from your authenticator app", needCode = true });
                        return;
                    default:
                        if (_loginGuard.RecordFailure(address, username))
                            Users.WriteAudit(username, "login_blocked", $"too many failed attempts from {address}");
                        resp.StatusCode = 401;
                        await SendJson(resp, outcome == LoginOutcome.BadCode
                            ? new { error = "Wrong code", needCode = true }
                            : (object)new { error = "Invalid username or password" });
                        return;
                }
            }
        }

        // Auth check for API
        // Two accepted forms:
        //   1. Config API token (Token property) → full access (master↔slave, legacy)
        //   2. User-database token → role-based access (web dashboard)
        WgsUser? authedUser = null;
        if (path.StartsWith("/api"))
        {
            var raw   = req.Headers["Authorization"] ?? req.QueryString["token"] ?? string.Empty;
            var token = raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? raw[7..] : raw;

            bool isApiToken  = token.Equals(Token, StringComparison.OrdinalIgnoreCase);
            bool isUserToken = !isApiToken && (Users?.ValidateToken(token, out authedUser) ?? false);

            // The master token isn't tied to a WgsUser row, so ValidateToken() never runs for
            // it and its "last used" time was previously invisible anywhere in the UI.
            if (isApiToken) ApiTokenLastUsed = DateTime.Now;

            if (!isApiToken && !isUserToken)
            {
                resp.StatusCode = 401;
                await SendJson(resp, new { error = "Unauthorized" });
                return;
            }
            // isApiToken → authedUser == null → full access (no Viewer restriction)
        }

        // Viewer role can't change server state (only applies to user-account logins)
        bool isViewer = authedUser?.Role == UserRole.Viewer;

        // Server history credits what this request sets off to the dashboard user. The master token is
        // WGS itself (the desktop app in service mode, or the owner's own scripts), so it stays "WGS".
        using var actor = authedUser != null ? ServerEventLog.As($"web: {authedUser.Username}") : null;

        // Per-server access restriction (WgsUser.AllowedServerIds) — applies uniformly to every
        // /api/servers/{id}/... route, regardless of sub-action, before any route-specific parsing
        // below. Empty AllowedServerIds = unrestricted (existing behavior, unchanged). The master
        // API token (authedUser == null) is never restricted — see the comment above isViewer.
        if (authedUser != null && authedUser.AllowedServerIds.Count > 0)
        {
            var scopeMatch = System.Text.RegularExpressions.Regex.Match(path, @"^/api/servers/([^/]+)(/.*)?$");
            if (scopeMatch.Success && !authedUser.AllowedServerIds.Contains(scopeMatch.Groups[1].Value))
            {
                resp.StatusCode = 403;
                await SendJson(resp, new { error = "You don't have access to this server" });
                return;
            }
        }

        try
        {
            // GET /api/me — lets the dashboard know whether to show admin-heavy action buttons
            // (Update/Backup) for the currently logged-in user, per their AllowedServerIds scoping.
            if (req.HttpMethod == "GET" && path == "/api/me")
            {
                await SendJson(resp, new {
                    username   = authedUser?.Username ?? "",
                    role       = authedUser?.RoleLabel ?? "Admin",
                    restricted = authedUser != null && authedUser.AllowedServerIds.Count > 0,
                });
                return;
            }

            if (path.StartsWith("/api/account/"))
            {
                await HandleAccountAsync(req, resp, path, authedUser);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/servers")
            {
                var servers = GetServers?.Invoke() ?? [];
                if (authedUser != null && authedUser.AllowedServerIds.Count > 0)
                    servers = servers.Where(s => authedUser.AllowedServerIds.Contains(s.Id));
                await SendJson(resp, servers.Select(s => new {
                    s.Id, s.DisplayName, s.GameId, Status = s.Status.ToString(),
                    s.ServerPort, s.MaxPlayers, s.CurrentPlayers,
                    Uptime = GetUptime?.Invoke(s.Id),
                    Notes = s.Notes ?? "" }));
                return;
            }

            // GET /api/servers/{id}
            var idMatch = System.Text.RegularExpressions.Regex.Match(path, @"^/api/servers/([^/]+)$");
            if (req.HttpMethod == "GET" && idMatch.Success)
            {
                var sid = idMatch.Groups[1].Value;
                var srv = GetServers?.Invoke().FirstOrDefault(s => s.Id == sid);
                if (srv == null) { resp.StatusCode = 404; await SendJson(resp, new { error = "Not found" }); return; }
                var uptime  = GetUptime?.Invoke(sid);
                var players = GetOnlinePlayers?.Invoke(sid)?.Select(p => new {
                    p.Name, p.SteamId, p.Ping, p.ConnectedSeconds, p.ConnectedText }) ?? [];
                await SendJson(resp, new {
                    srv.Id, srv.DisplayName, srv.GameId, Status = srv.Status.ToString(),
                    srv.ServerPort, srv.MaxPlayers, srv.CurrentPlayers,
                    Uptime = uptime ?? "--:--:--",
                    Players = players,
                    Notes  = srv.Notes ?? "",
                });
                return;
            }

            // GET /api/servers/{id}/log?offset=N
            var logParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (req.HttpMethod == "GET" && logParts.Length == 4
                && logParts[0] == "api" && logParts[1] == "servers" && logParts[3] == "log")
            {
                var serverId = logParts[2];
                int.TryParse(req.QueryString["offset"], out var offset);
                var result = GetLog?.Invoke(serverId, offset) ?? (new List<string>(), new List<string>(), offset);
                await SendJson(resp, new { lines = result.lines, types = result.types, nextOffset = result.nextOffset });
                return;
            }

            // GET /api/servers/{id}/perf?minutes=N
            if (req.HttpMethod == "GET" && logParts.Length == 4
                && logParts[0] == "api" && logParts[1] == "servers" && logParts[3] == "perf")
            {
                var serverId = logParts[2];
                int.TryParse(req.QueryString["minutes"], out var minutes);
                if (minutes <= 0) minutes = 5;
                var samples = GetPerfSamples?.Invoke(serverId, minutes) ?? [];
                await SendJson(resp, samples.Select(s => new { t = s.time, cpu = Math.Round(s.cpu, 1), mem = s.memMb }));
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/system")
            {
                var m = GetMetrics?.Invoke();
                var net = GetNetwork?.Invoke();
                await SendJson(resp, m != null ? new {
                    CpuPercent   = Math.Round(m.CpuPercent, 1),
                    MemUsedGb    = Math.Round(m.MemUsedGb, 1),
                    MemTotalGb   = Math.Round(m.MemTotalGb, 1),
                    NetworkInKbs  = net.HasValue ? Math.Round(net.Value.inKbs  / 1024, 1) : (double?)null,
                    NetworkOutKbs = net.HasValue ? Math.Round(net.Value.outKbs / 1024, 1) : (double?)null,
                } : new object());
                return;
            }

            // GET /api/servers/{id}/backups
            var backupParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (req.HttpMethod == "GET" && backupParts.Length == 4
                && backupParts[0] == "api" && backupParts[1] == "servers" && backupParts[3] == "backups")
            {
                var serverId = backupParts[2];
                var backups  = GetBackups?.Invoke(serverId) ?? [];
                await SendJson(resp, backups.Select(b => new {
                    b.fileName,
                    b.sizeText,
                    createdAt = b.createdAt.ToString("yyyy-MM-dd HH:mm:ss")
                }));
                return;
            }

            // POST /api/servers/{id}/restore  body: { "fileName": "..." }
            if (req.HttpMethod == "POST" && backupParts.Length == 4
                && backupParts[0] == "api" && backupParts[1] == "servers" && backupParts[3] == "restore")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = backupParts[2];
                using var reader2 = new System.IO.StreamReader(req.InputStream);
                var body2 = await reader2.ReadToEndAsync();
                var doc2  = JsonDocument.Parse(body2.Length > 0 ? body2 : "{}");
                var fileName = doc2.RootElement.TryGetProperty("fileName", out var fn) ? fn.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(fileName)) { resp.StatusCode = 400; await SendJson(resp, new { error = "fileName required" }); return; }
                // Reject path traversal: must be a bare filename with no directory component
                if (fileName != System.IO.Path.GetFileName(fileName)
                    || fileName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
                {
                    resp.StatusCode = 400;
                    await SendJson(resp, new { error = "Invalid fileName" });
                    return;
                }
                var err = RestoreBackup != null ? await RestoreBackup(serverId, fileName) : "Restore not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "restore", $"server={serverId} file={fileName}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/servers/{targetId}/restore-from-backup  body: { sourceId, fileName }
            // Fills a newly created server from another server's backup (Restore as new server).
            if (req.HttpMethod == "POST" && backupParts.Length == 4
                && backupParts[0] == "api" && backupParts[1] == "servers" && backupParts[3] == "restore-from-backup")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var targetId = backupParts[2];
                using var rnDoc = await ParseBodyAsync(req);
                var sourceId = rnDoc.RootElement.TryGetProperty("sourceId", out var si) ? si.GetString() ?? "" : "";
                var rnFile   = rnDoc.RootElement.TryGetProperty("fileName", out var rf) ? rf.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(rnFile)
                    || rnFile != System.IO.Path.GetFileName(rnFile) || rnFile.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
                {
                    resp.StatusCode = 400; await SendJson(resp, new { error = "sourceId and a plain fileName are required" }); return;
                }
                // The per-server check above covered the target; the backup's server must be allowed too.
                if (authedUser != null && authedUser.AllowedServerIds.Count > 0 && !authedUser.AllowedServerIds.Contains(sourceId))
                {
                    resp.StatusCode = 403; await SendJson(resp, new { error = "You don't have access to this server" }); return;
                }
                var rnErr = RestoreBackupAsNew != null ? await RestoreBackupAsNew(sourceId, rnFile, targetId) : "Restore not available";
                if (rnErr != null) { resp.StatusCode = 400; await SendJson(resp, new { error = rnErr }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "restore_as_new", $"from={sourceId} file={rnFile} to={targetId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // GET /api/servers/{id}/log/download — full log as text file
            var dlParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (req.HttpMethod == "GET" && dlParts.Length == 5
                && dlParts[0] == "api" && dlParts[1] == "servers" && dlParts[3] == "log" && dlParts[4] == "download")
            {
                var serverId = dlParts[2];
                var lines    = GetFullLog?.Invoke(serverId) ?? [];
                var text     = string.Join("\n", lines);
                var bytes    = System.Text.Encoding.UTF8.GetBytes(text);
                resp.ContentType     = "text/plain; charset=utf-8";
                resp.ContentLength64 = bytes.Length;
                resp.Headers["Content-Disposition"] = $"attachment; filename=\"{serverId}_console.log\"";
                await resp.OutputStream.WriteAsync(bytes);
                resp.Close();
                return;
            }

            // GET /api/scheduled-tasks
            if (req.HttpMethod == "GET" && path == "/api/scheduled-tasks")
            {
                var tasks = GetScheduledTasks?.Invoke() ?? [];
                await SendJson(resp, tasks.Select(t => new {
                    t.Id, t.ServerId, t.ServerName,
                    action    = t.ActionText,
                    frequency = t.FrequencyText,
                    t.IsEnabled,
                    lastRun = t.LastRun?.ToString("yyyy-MM-dd HH:mm"),
                    nextRun = t.NextRun?.ToString("yyyy-MM-dd HH:mm")
                }));
                return;
            }

            // POST /api/scheduled-tasks/{id}/run
            var stParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (req.HttpMethod == "POST" && stParts.Length == 4
                && stParts[0] == "api" && stParts[1] == "scheduled-tasks" && stParts[3] == "run")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var taskId = stParts[2];
                var err    = RunScheduledTask != null ? await RunScheduledTask(taskId) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "run_scheduled_task", $"id={taskId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // PATCH /api/servers/{id}/notes  body: { "notes": "..." }
            var notesParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (req.HttpMethod == "PATCH" && notesParts.Length == 4
                && notesParts[0] == "api" && notesParts[1] == "servers" && notesParts[3] == "notes")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = notesParts[2];
                using var nr = new System.IO.StreamReader(req.InputStream);
                var nbody    = await nr.ReadToEndAsync();
                var ndoc     = JsonDocument.Parse(nbody.Length > 0 ? nbody : "{}");
                var notes    = ndoc.RootElement.TryGetProperty("notes", out var nv) ? nv.GetString() ?? "" : "";
                if (notes.Length > 2000) notes = notes[..2000];
                var nerr = SaveNote != null ? await SaveNote(serverId, notes) : "Not available";
                if (nerr != null) { resp.StatusCode = 400; await SendJson(resp, new { error = nerr }); return; }
                await SendJson(resp, new { ok = true });
                return;
            }

            // ═══════════════════════════════════════════════════════════════════
            // Remote-backend routes — the HTTP surface RemoteServerBackend calls to
            // implement IServerBackend (Services/IServerBackend.cs). Additive only;
            // must all resolve (return) before the generic action dispatcher below,
            // since several of these paths would otherwise match its pattern.
            // ═══════════════════════════════════════════════════════════════════
            var np = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            bool IsServerSub(string seg) => np.Length >= 4 && np[0] == "api" && np[1] == "servers" && np[3] == seg;
            bool IsServerSub2(string seg, string seg2) => np.Length >= 5 && IsServerSub(seg) && np[4] == seg2;

            // ── Config files ─────────────────────────────────────────────────────

            // GET /api/servers/{id}/config-files
            if (req.HttpMethod == "GET" && np.Length == 4 && IsServerSub("config-files"))
            {
                var files = GetConfigFiles != null ? await GetConfigFiles(np[2]) : [];
                await SendJson(resp, files.Select(f => new { f.Name, f.Path }));
                return;
            }

            // GET /api/servers/{id}/config-files/content?path=...
            if (req.HttpMethod == "GET" && IsServerSub2("config-files", "content"))
            {
                var content = ReadConfigFile != null ? await ReadConfigFile(np[2], req.QueryString["path"] ?? "") : "";
                await SendJson(resp, new { content });
                return;
            }

            // POST /api/servers/{id}/config-files/save  body: { path, content }
            if (req.HttpMethod == "POST" && IsServerSub2("config-files", "save"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var filePath  = doc.RootElement.TryGetProperty("path", out var pv) ? pv.GetString() ?? "" : "";
                var content   = doc.RootElement.TryGetProperty("content", out var cv) ? cv.GetString() ?? "" : "";
                var err = SaveConfigFile != null ? await SaveConfigFile(serverId, filePath, content) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "save_config_file", $"server={serverId} file={filePath}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // GET /api/servers/{id}/config-files/snapshots?path=...
            if (req.HttpMethod == "GET" && IsServerSub2("config-files", "snapshots"))
            {
                var snaps = GetConfigSnapshots != null ? await GetConfigSnapshots(np[2], req.QueryString["path"] ?? "") : [];
                await SendJson(resp, snaps.Select(s => new { s.FilePath, savedAt = s.SavedAt.ToString("yyyy-MM-dd HH:mm:ss") }));
                return;
            }

            // POST /api/servers/{id}/config-files/restore-snapshot  body: { snapshotPath }
            if (req.HttpMethod == "POST" && IsServerSub2("config-files", "restore-snapshot"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var snapPath  = doc.RootElement.TryGetProperty("snapshotPath", out var sv) ? sv.GetString() ?? "" : "";
                var err = RestoreConfigSnapshot != null ? await RestoreConfigSnapshot(serverId, snapPath) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "restore_config_snapshot", $"server={serverId} snapshot={snapPath}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Config presets ───────────────────────────────────────────────────

            // POST /api/servers/{id}/presets/apply  body: { configFile, name, values: {K:V} }
            if (req.HttpMethod == "POST" && IsServerSub2("presets", "apply"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var configFile = doc.RootElement.TryGetProperty("configFile", out var cf) ? cf.GetString() ?? "" : "";
                var name        = doc.RootElement.TryGetProperty("name", out var nv) ? nv.GetString() ?? "" : "";
                var values = doc.RootElement.TryGetProperty("values", out var vv) && vv.ValueKind == JsonValueKind.Object
                    ? vv.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                    : new Dictionary<string, string>();
                var backupPath = ApplyPreset != null ? await ApplyPreset(serverId, configFile, values) : null;
                Users?.WriteAudit(authedUser?.Username ?? "api", "apply_preset", $"server={serverId} preset={name}");
                await SendJson(resp, new { ok = backupPath != null, backupPath });
                return;
            }

            // ── Mod frameworks ───────────────────────────────────────────────────
            var modFrameworks = new[] { "oxide", "paper", "spigot", "purpur", "fabric", "forge", "vanilla" };

            // POST /api/servers/{id}/mods/{framework}/install
            if (req.HttpMethod == "POST" && np.Length == 6
                && np[0] == "api" && np[1] == "servers" && np[3] == "mods" && np[5] == "install")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId  = np[2];
                var framework = np[4];
                if (Array.IndexOf(modFrameworks, framework) < 0)
                {
                    resp.StatusCode = 400;
                    await SendJson(resp, new { error = "Unknown mod framework" });
                    return;
                }
                var err = InstallModFramework != null ? await InstallModFramework(serverId, framework) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "install_mod_framework", $"server={serverId} framework={framework}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Thunderstore mods ────────────────────────────────────────────────

            // GET /api/servers/{id}/thunderstore/mods?check=0|1
            if (req.HttpMethod == "GET" && IsServerSub2("thunderstore", "mods"))
            {
                try
                {
                    var list = GetThunderstoreMods != null ? await GetThunderstoreMods(np[2], req.QueryString["check"] == "1") : [];
                    await SendJson(resp, new { mods = list.Select(m => new { m.Id, m.Version, m.Enabled, m.Requested, m.IsLoader, m.Dependencies, m.LatestVersion }) });
                }
                catch (Exception ex) { resp.StatusCode = 400; await SendJson(resp, new { error = ex.Message }); }
                return;
            }

            // POST /api/servers/{id}/thunderstore/{install|uninstall|toggle|update}  body: { value, enabled }
            // Installing a mod puts third-party code on the host, so viewers are refused.
            if (req.HttpMethod == "POST" && np.Length == 5 && np[0] == "api" && np[1] == "servers" && np[3] == "thunderstore"
                && np[4] is "install" or "uninstall" or "toggle" or "update")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                using var doc = await ParseBodyAsync(req);
                var value   = doc.RootElement.TryGetProperty("value", out var vp) ? vp.GetString() ?? "" : "";
                var enabled = doc.RootElement.TryGetProperty("enabled", out var ep) && ep.ValueKind == JsonValueKind.True;
                if (ThunderstoreAction == null) { resp.StatusCode = 400; await SendJson(resp, new { error = "Not available" }); return; }
                try
                {
                    var log = await ThunderstoreAction(np[2], np[4], value, enabled);
                    Users?.WriteAudit(authedUser?.Username ?? "api", "thunderstore_" + np[4], $"server={np[2]} value={value}");
                    await SendJson(resp, new { ok = true, log });
                }
                catch (Exception ex) { resp.StatusCode = 400; await SendJson(resp, new { error = ex.Message }); }
                return;
            }

            // ── SourceMod plugins ────────────────────────────────────────────────

            // GET /api/servers/{id}/sourcemod/plugins
            if (req.HttpMethod == "GET" && IsServerSub2("sourcemod", "plugins"))
            {
                var (active, disabled) = GetSourceModPlugins != null
                    ? await GetSourceModPlugins(np[2])
                    : (new List<SourceModPlugin>(), new List<SourceModPlugin>());
                await SendJson(resp, new {
                    active   = active.Select(p => new { p.FileName, p.Name, p.IsDisabled }),
                    disabled = disabled.Select(p => new { p.FileName, p.Name, p.IsDisabled }),
                });
                return;
            }

            // POST /api/servers/{id}/sourcemod/toggle  body: { fileName, enabled }
            if (req.HttpMethod == "POST" && IsServerSub2("sourcemod", "toggle"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var fileName  = doc.RootElement.TryGetProperty("fileName", out var fv) ? fv.GetString() ?? "" : "";
                var enabled   = doc.RootElement.TryGetProperty("enabled", out var ev) && ev.GetBoolean();
                if (SetSourceModPluginEnabled != null) await SetSourceModPluginEnabled(serverId, fileName, enabled);
                Users?.WriteAudit(authedUser?.Username ?? "api", "sourcemod_toggle", $"server={serverId} file={fileName} enabled={enabled}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Steam Workshop ───────────────────────────────────────────────────

            // GET /api/servers/{id}/workshop/mods
            if (req.HttpMethod == "GET" && IsServerSub2("workshop", "mods"))
            {
                var mods = GetWorkshopMods != null ? await GetWorkshopMods(np[2]) : [];
                await SendJson(resp, mods.Select(m => new { m.ServerId, m.ModId, m.ModName, m.IsEnabled, m.LastUpdated }));
                return;
            }

            // GET /api/servers/{id}/workshop/search?q=...
            if (req.HttpMethod == "GET" && IsServerSub2("workshop", "search"))
            {
                var items = SearchWorkshop != null ? await SearchWorkshop(np[2], req.QueryString["q"] ?? "") : [];
                await SendJson(resp, items.Select(i => new { i.PublishedFileId, i.Title, i.Description, i.PreviewUrl, i.IsInstalled, i.InstallPath }));
                return;
            }

            // POST /api/servers/{id}/workshop/install  body: { itemId }
            if (req.HttpMethod == "POST" && IsServerSub2("workshop", "install"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var itemId = doc.RootElement.TryGetProperty("itemId", out var iv) ? iv.GetUInt64() : 0UL;
                var err = InstallWorkshopItem != null ? await InstallWorkshopItem(serverId, itemId) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "workshop_install", $"server={serverId} item={itemId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/servers/{id}/workshop/uninstall  body: { modId }
            if (req.HttpMethod == "POST" && IsServerSub2("workshop", "uninstall"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var modId = doc.RootElement.TryGetProperty("modId", out var mv) ? mv.GetUInt64() : 0UL;
                var err = UninstallWorkshopItem != null ? await UninstallWorkshopItem(serverId, modId) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "workshop_uninstall", $"server={serverId} item={modId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/servers/{id}/workshop/toggle  body: { modId, enabled }
            if (req.HttpMethod == "POST" && IsServerSub2("workshop", "toggle"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var modId   = doc.RootElement.TryGetProperty("modId", out var mv) ? mv.GetUInt64() : 0UL;
                var enabled = doc.RootElement.TryGetProperty("enabled", out var ev) && ev.GetBoolean();
                var err = SetWorkshopModEnabled != null ? await SetWorkshopModEnabled(serverId, modId, enabled) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "workshop_toggle", $"server={serverId} item={modId} enabled={enabled}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // GET /api/servers/{id}/workshop/outdated
            if (req.HttpMethod == "GET" && IsServerSub2("workshop", "outdated"))
            {
                var mods = CheckOutdatedMods != null ? await CheckOutdatedMods(np[2]) : [];
                await SendJson(resp, mods.Select(m => new { m.ServerId, m.ModId, m.ModName, m.IsEnabled, m.LastUpdated }));
                return;
            }

            // POST /api/servers/{id}/workshop/update  body: { modIds: [..] } (omitted/empty = update all)
            if (req.HttpMethod == "POST" && IsServerSub2("workshop", "update"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                List<ulong>? modIds = doc.RootElement.TryGetProperty("modIds", out var mi) && mi.ValueKind == JsonValueKind.Array
                    ? mi.EnumerateArray().Select(e => e.GetUInt64()).ToList()
                    : null;
                var err = UpdateWorkshopMods != null ? await UpdateWorkshopMods(serverId, modIds) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "workshop_update", $"server={serverId} count={(modIds?.Count.ToString() ?? "all")}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Cleanup ───────────────────────────────────────────────────────────

            // POST /api/servers/{id}/cleanup-junk
            if (req.HttpMethod == "POST" && np.Length == 4 && IsServerSub("cleanup-junk"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                var removed = CleanupJunkFiles != null ? await CleanupJunkFiles(serverId) : [];
                Users?.WriteAudit(authedUser?.Username ?? "api", "cleanup_junk", $"server={serverId} removed={removed.Count}");
                await SendJson(resp, new { ok = true, removed });
                return;
            }

            // ── Templates (global, per-GameId — not per-server; see TemplateService) ────

            // POST /api/servers/{id}/templates/save  body: { name, description, category, tags: [..] }
            if (req.HttpMethod == "POST" && IsServerSub2("templates", "save"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var name        = doc.RootElement.TryGetProperty("name", out var nv) ? nv.GetString() ?? "" : "";
                var description = doc.RootElement.TryGetProperty("description", out var dv) ? dv.GetString() ?? "" : "";
                var category    = doc.RootElement.TryGetProperty("category", out var cv) ? cv.GetString() ?? "" : "";
                var tags = doc.RootElement.TryGetProperty("tags", out var tv) && tv.ValueKind == JsonValueKind.Array
                    ? tv.EnumerateArray().Select(e => e.GetString() ?? "").ToList()
                    : new List<string>();
                if (SaveAsTemplate != null) await SaveAsTemplate(serverId, name, description, category, tags);
                Users?.WriteAudit(authedUser?.Username ?? "api", "save_template", $"server={serverId} name={name}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/servers/{id}/templates/apply  body: { templateId }
            if (req.HttpMethod == "POST" && IsServerSub2("templates", "apply"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var templateId = doc.RootElement.TryGetProperty("templateId", out var tv) ? tv.GetString() ?? "" : "";
                var err = ApplyTemplate != null ? await ApplyTemplate(serverId, templateId) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "apply_template", $"server={serverId} template={templateId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/templates/{id}/clone
            if (req.HttpMethod == "POST" && np.Length == 4 && np[0] == "api" && np[1] == "templates" && np[3] == "clone")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var templateId = np[2];
                var clone = CloneTemplate != null ? await CloneTemplate(templateId) : null;
                if (clone == null) { resp.StatusCode = 404; await SendJson(resp, new { error = "Template not found" }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "clone_template", $"template={templateId}");
                await SendJson(resp, clone);
                return;
            }

            // POST /api/templates/{id}/delete
            if (req.HttpMethod == "POST" && np.Length == 4 && np[0] == "api" && np[1] == "templates" && np[3] == "delete")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var templateId = np[2];
                var err = DeleteTemplate != null ? await DeleteTemplate(templateId) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "delete_template", $"template={templateId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Scheduled tasks — add/remove (list + run-now already existed above) ─────

            // POST /api/scheduled-tasks  body: ScheduledTask JSON
            if (req.HttpMethod == "POST" && path == "/api/scheduled-tasks")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                using var taskDoc = await ParseBodyAsync(req);
                var task = JsonSerializer.Deserialize<ScheduledTask>(taskDoc.RootElement.GetRawText());
                if (task == null) { resp.StatusCode = 400; await SendJson(resp, new { error = "Invalid task" }); return; }
                if (AddScheduledTask != null) await AddScheduledTask(task);
                Users?.WriteAudit(authedUser?.Username ?? "api", "add_scheduled_task", $"server={task.ServerId} action={task.Action}");
                await SendJson(resp, new { ok = true, id = task.Id });
                return;
            }

            // POST /api/scheduled-tasks/{id}/delete
            if (req.HttpMethod == "POST" && np.Length == 4
                && np[0] == "api" && np[1] == "scheduled-tasks" && np[3] == "delete")
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var taskId = np[2];
                var err = RemoveScheduledTask != null ? await RemoveScheduledTask(taskId) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "remove_scheduled_task", $"id={taskId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Quick commands (persisted on GameServer) ─────────────────────────

            // POST /api/servers/{id}/quick-commands  body: { label, command }
            if (req.HttpMethod == "POST" && np.Length == 4 && IsServerSub("quick-commands"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var qc = JsonSerializer.Deserialize<QuickCommand>(doc.RootElement.GetRawText()) ?? new QuickCommand();
                if (AddQuickCommand != null) await AddQuickCommand(serverId, qc);
                Users?.WriteAudit(authedUser?.Username ?? "api", "add_quick_command", $"server={serverId} label={qc.Label}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/servers/{id}/quick-commands/remove  body: { label, command }
            if (req.HttpMethod == "POST" && IsServerSub2("quick-commands", "remove"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var qc = JsonSerializer.Deserialize<QuickCommand>(doc.RootElement.GetRawText()) ?? new QuickCommand();
                if (RemoveQuickCommand != null) await RemoveQuickCommand(serverId, qc);
                Users?.WriteAudit(authedUser?.Username ?? "api", "remove_quick_command", $"server={serverId} label={qc.Label}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Log-watch rules (persisted on GameServer) ────────────────────────

            // POST /api/servers/{id}/log-watch-rules  body: LogWatchRule JSON
            if (req.HttpMethod == "POST" && np.Length == 4 && IsServerSub("log-watch-rules"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var rule = JsonSerializer.Deserialize<Models.LogWatchRule>(doc.RootElement.GetRawText()) ?? new Models.LogWatchRule();
                if (AddLogWatchRule != null) await AddLogWatchRule(serverId, rule);
                Users?.WriteAudit(authedUser?.Username ?? "api", "add_log_watch_rule", $"server={serverId} keyword={rule.Keyword}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/servers/{id}/log-watch-rules/remove  body: LogWatchRule JSON
            if (req.HttpMethod == "POST" && IsServerSub2("log-watch-rules", "remove"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var rule = JsonSerializer.Deserialize<Models.LogWatchRule>(doc.RootElement.GetRawText()) ?? new Models.LogWatchRule();
                if (RemoveLogWatchRule != null) await RemoveLogWatchRule(serverId, rule);
                Users?.WriteAudit(authedUser?.Username ?? "api", "remove_log_watch_rule", $"server={serverId} keyword={rule.Keyword}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Lifecycle: kill (Start/Stop/Restart/Update/Backup/Cmd already existed as the
            // generic action dispatcher below; Kill is a distinct force-kill IServerBackend needs
            // that was never one of that dispatcher's cases) ────────────────────────────
            // POST /api/servers/{id}/kill
            if (req.HttpMethod == "POST" && np.Length == 4 && IsServerSub("kill"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                await (KillServer?.Invoke(serverId) ?? Task.CompletedTask);
                Users?.WriteAudit(authedUser?.Username ?? "api", "kill", $"server={serverId}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Online players ───────────────────────────────────────────────────

            // GET /api/servers/{id}/events?max=N — the server's history, newest first
            if (req.HttpMethod == "GET" && np.Length == 4 && IsServerSub("events"))
            {
                var max = int.TryParse(req.QueryString["max"], out var m) ? Math.Clamp(m, 1, 2000) : 300;
                var events = await Task.Run(() => ServerEventLog.Read(np[2], max));
                await SendJson(resp, events);
                return;
            }

            // GET /api/servers/{id}/tickrate — the game's own tick rate / server FPS (web API or log games), or null
            if (req.HttpMethod == "GET" && np.Length == 4 && IsServerSub("tickrate"))
            {
                var server = GetServers?.Invoke().FirstOrDefault(s => s.Id == np[2]);
                Games.TickRate? rate = null;
                if (server != null && server.Status == ServerStatus.Running)
                {
                    try
                    {
                        if (GetTickRate != null) rate = await GetTickRate(server);
                        else if (Games.GameRegistry.Get(server.GameId) is Games.ITickRateApiPlugin api) rate = await api.GetTickRateAsync(server);
                    }
                    catch { }
                }
                await SendJson(resp, rate is null ? new { } : rate);   // {} = no reading
                return;
            }

            // GET /api/servers/{id}/players
            if (req.HttpMethod == "GET" && np.Length == 4 && IsServerSub("players"))
            {
                var players = GetOnlinePlayers?.Invoke(np[2]) ?? [];
                await SendJson(resp, players.Select(p => new { p.Name, p.SteamId, p.Ping, p.ConnectedSeconds, p.ConnectedText }));
                return;
            }

            // ── FiveM/RedM build-channel choice (remote install pause placeholder) ──────

            // GET /api/servers/{id}/install/build-channel
            if (req.HttpMethod == "GET" && IsServerSub2("install", "build-channel"))
            {
                if (_pendingBuildChoices.TryGetValue(np[2], out var pending))
                    await SendJson(resp, new { pending = true, recommended = pending.Recommended, latest = pending.Latest });
                else
                    await SendJson(resp, new { pending = false, recommended = (string?)null, latest = (string?)null });
                return;
            }

            // POST /api/servers/{id}/install/build-channel  body: { useLatest }
            if (req.HttpMethod == "POST" && IsServerSub2("install", "build-channel"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var useLatest = doc.RootElement.TryGetProperty("useLatest", out var ul) && ul.GetBoolean();
                if (!_pendingBuildChoices.TryRemove(serverId, out var pending))
                {
                    resp.StatusCode = 404;
                    await SendJson(resp, new { error = "No pending build-channel choice for this server" });
                    return;
                }
                pending.Resolution.TrySetResult(useLatest);
                Users?.WriteAudit(authedUser?.Username ?? "api", "submit_build_channel_choice", $"server={serverId} useLatest={useLatest}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // ── Backups — detailed create/delete/cleanup ─────────────────────────

            // POST /api/servers/{id}/backups/create
            if (req.HttpMethod == "POST" && IsServerSub2("backups", "create"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                var entry = CreateBackupDetailed != null ? await CreateBackupDetailed(serverId) : null;
                if (entry == null) { resp.StatusCode = 400; await SendJson(resp, new { error = "Backup failed" }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "backup", $"server={serverId}");
                await SendJson(resp, new {
                    entry.FilePath, entry.FileName, entry.ServerName,
                    createdAt = entry.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    entry.SizeBytes, entry.IsIncremental, entry.BaseFilePath,
                });
                return;
            }

            // POST /api/servers/{id}/backups/delete  body: { fileName }
            if (req.HttpMethod == "POST" && IsServerSub2("backups", "delete"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                using var doc = await ParseBodyAsync(req);
                var fileName  = doc.RootElement.TryGetProperty("fileName", out var fv) ? fv.GetString() ?? "" : "";
                var err = DeleteBackup != null ? await DeleteBackup(serverId, fileName) : "Not available";
                if (err != null) { resp.StatusCode = 400; await SendJson(resp, new { error = err }); return; }
                Users?.WriteAudit(authedUser?.Username ?? "api", "delete_backup", $"server={serverId} file={fileName}");
                await SendJson(resp, new { ok = true });
                return;
            }

            // POST /api/servers/{id}/backups/cleanup
            if (req.HttpMethod == "POST" && IsServerSub2("backups", "cleanup"))
            {
                if (isViewer) { resp.StatusCode = 403; await SendJson(resp, new { error = "Forbidden" }); return; }
                var serverId = np[2];
                var deleted = CleanupBackups != null ? await CleanupBackups(serverId) : [];
                Users?.WriteAudit(authedUser?.Username ?? "api", "cleanup_backups", $"server={serverId} count={deleted.Count}");
                await SendJson(resp, deleted.Select(d => new {
                    d.FilePath, d.FileName, d.ServerName,
                    createdAt = d.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    d.SizeBytes, d.IsIncremental, d.BaseFilePath,
                }));
                return;
            }

            // POST /api/servers/{id}/{action}
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (req.HttpMethod == "POST" && parts.Length >= 3 && parts[0] == "api" && parts[1] == "servers")
            {
                var id     = parts[2];
                var action = parts.Length >= 4 ? parts[3] : string.Empty;

                // Viewers may not start, stop, backup, or send commands
                var writeActions = new[] { "start", "stop", "restart", "update", "validate", "cmd", "backup" };
                if (isViewer && Array.IndexOf(writeActions, action) >= 0)
                {
                    resp.StatusCode = 403;
                    await SendJson(resp, new { error = "Forbidden: Viewer role cannot modify server state" });
                    return;
                }

                switch (action)
                {
                    case "start":   await (StartServer?.Invoke(id) ?? Task.CompletedTask); break;
                    case "stop":    await (StopServer?.Invoke(id)  ?? Task.CompletedTask); break;
                    case "restart": await (RestartServer?.Invoke(id) ?? Task.CompletedTask); break;
                    case "update":  await (UpdateServer?.Invoke(id) ?? Task.CompletedTask); break;
                    case "validate":
                        Users?.WriteAudit(authedUser?.Username ?? "api", "validate", $"server={id}");
                        await (ValidateServer?.Invoke(id) ?? Task.CompletedTask); break;
                    case "backup":  await (BackupServer?.Invoke(id) ?? Task.CompletedTask); break;
                    case "cmd":
                        using (var reader = new System.IO.StreamReader(req.InputStream))
                        {
                            var body = await reader.ReadToEndAsync();
                            var doc  = JsonDocument.Parse(body.Length > 0 ? body : "{}");
                            var cmd  = doc.RootElement.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
                            if (!string.IsNullOrEmpty(cmd))
                                Users?.WriteAudit(authedUser?.Username ?? "api", "console_cmd",
                                    $"server={id} cmd={cmd}");
                            await (SendCmd?.Invoke(id, cmd) ?? Task.CompletedTask);
                        }
                        break;
                    default:
                        resp.StatusCode = 404;
                        await SendJson(resp, new { error = "Unknown action" });
                        return;
                }
                if (action != "cmd")
                    Users?.WriteAudit(authedUser?.Username ?? "api", action, $"server={id}");
                await SendJson(resp, new { ok = true });
                return;
            }

            resp.StatusCode = 404;
            await SendJson(resp, new { error = "Not found" });
        }
        catch (Exception ex)
        {
            resp.StatusCode = 500;
            try { await SendJson(resp, new { error = ex.Message }); } catch { }
        }
        finally
        {
            try { resp.Close(); } catch { }
        }
    }

    private async Task<bool> RefuseIfBlockedAsync(HttpListenerResponse resp, string address, string username)
    {
        var wait = _loginGuard.BlockedFor(address, username);
        if (wait == null) return false;
        var minutes = Math.Max(1, (int)Math.Ceiling(wait.Value.TotalMinutes));
        resp.StatusCode = 429;
        resp.Headers["Retry-After"] = ((int)Math.Ceiling(wait.Value.TotalSeconds)).ToString();
        await SendJson(resp, new { error = $"Too many failed sign-in attempts. Try again in {minutes} minute{(minutes == 1 ? "" : "s")}." });
        return true;
    }

    // Two-factor sign-in for the signed-in dashboard user. Turning it on or off needs the password
    // (and, to turn it off, a current code), so a copied token alone can't change it.
    //   GET  /api/account/info          → { username, twoFactor }
    //   POST /api/account/2fa/begin     { password }        → { secret, uri, qr } (data: URL of a PNG)
    //   POST /api/account/2fa/enable    { code }            → { ok }
    //   POST /api/account/2fa/disable   { password, code }  → { ok }
    private async Task HandleAccountAsync(HttpListenerRequest req, HttpListenerResponse resp, string path, WgsUser? user)
    {
        if (Users == null || user == null)
        {
            resp.StatusCode = 400;
            await SendJson(resp, new { error = "Sign in with a username and password to manage your account" });
            return;
        }
        var address = LoginGuard.ClientAddress(req);

        if (req.HttpMethod == "GET" && path == "/api/account/info")
        {
            await SendJson(resp, new { username = user.Username, twoFactor = user.TwoFactorEnabled });
            return;
        }
        if (req.HttpMethod != "POST") { resp.StatusCode = 404; await SendJson(resp, new { error = "Not found" }); return; }

        JsonDocument doc;
        try { doc = await ParseBodyAsync(req); }
        catch { resp.StatusCode = 400; await SendJson(resp, new { error = "Invalid request" }); return; }
        using (doc)
        {
            var password = doc.RootElement.TryGetProperty("password", out var p) ? p.GetString() ?? "" : "";
            var code     = doc.RootElement.TryGetProperty("code",     out var c) ? c.GetString() ?? "" : "";

            if (path == "/api/account/2fa/begin")
            {
                if (await RefuseIfBlockedAsync(resp, address, user.Username)) return;
                if (!Users.PasswordMatches(user.Username, password))
                {
                    _loginGuard.RecordFailure(address, user.Username);
                    resp.StatusCode = 403; await SendJson(resp, new { error = "Wrong password" }); return;
                }
                var secret = Users.BeginTwoFactorSetup(user.Id);
                var uri    = Totp.OtpAuthUri(user.Username, secret);
                await SendJson(resp, new { secret = Totp.Pretty(secret), uri, qr = QrDataUrl(uri) });
                return;
            }
            if (path == "/api/account/2fa/enable")
            {
                if (!Users.EnableTwoFactor(user.Id, code, user.Username))
                {
                    resp.StatusCode = 400;
                    await SendJson(resp, new { error = "The code doesn't match. Check that the phone's clock is right and try the newest code." });
                    return;
                }
                await SendJson(resp, new { ok = true });
                return;
            }
            if (path == "/api/account/2fa/disable")
            {
                if (await RefuseIfBlockedAsync(resp, address, user.Username)) return;
                var outcome = Users.Login(user.Username, password, code, address, out _, recordLogin: false);
                if (outcome != LoginOutcome.Ok)
                {
                    _loginGuard.RecordFailure(address, user.Username);
                    resp.StatusCode = 403;
                    await SendJson(resp, new { error = outcome == LoginOutcome.BadCredentials ? "Wrong password" : "Wrong code" });
                    return;
                }
                Users.DisableTwoFactor(user.Id, user.Username);
                await SendJson(resp, new { ok = true });
                return;
            }
        }
        resp.StatusCode = 404;
        await SendJson(resp, new { error = "Not found" });
    }

    /// <summary>A QR code of <paramref name="text"/> as a PNG data: URL (for authenticator apps to scan).</summary>
    public static string QrDataUrl(string text)
    {
        using var gen  = new QRCoder.QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
        var png = new QRCoder.PngByteQRCode(data).GetGraphic(6);
        return "data:image/png;base64," + Convert.ToBase64String(png);
    }

    private static async Task SendJson(HttpListenerResponse resp, object data)
    {
        var json  = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = false });
        var bytes = Encoding.UTF8.GetBytes(json);
        resp.ContentType     = "application/json";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    /// <summary>Reads and parses a request body as JSON (empty body → "{}"), same pattern used
    /// inline throughout HandleRequest — factored out for the newer, body-heavier routes.</summary>
    private static async Task<JsonDocument> ParseBodyAsync(HttpListenerRequest req)
    {
        using var reader = new System.IO.StreamReader(req.InputStream);
        var body = await reader.ReadToEndAsync();
        return JsonDocument.Parse(body.Length > 0 ? body : "{}");
    }

    private static byte[]? _logoBytes;

    private static async Task SendLogoAsync(HttpListenerResponse resp)
    {
        try
        {
            _logoBytes ??= ReadLogoBytes();
            if (_logoBytes == null) { resp.StatusCode = 404; resp.Close(); return; }
            resp.ContentType     = "image/x-icon";
            resp.ContentLength64 = _logoBytes.Length;
            resp.Headers["Cache-Control"] = "public, max-age=86400";
            await resp.OutputStream.WriteAsync(_logoBytes);
            resp.Close();
        }
        catch { resp.StatusCode = 500; resp.Close(); }
    }

    private static byte[]? ReadLogoBytes()
    {
        // favicon.ico ships as a WPF "Resource" (pack URI), bundled inside the exe rather than
        // copied to the publish folder as a loose file. Using the same icon as the app's own
        // window/taskbar icon, not the "WGS" text logo, since the shield reads more clearly at
        // the small sizes browser tabs and inline headers render it at.
        try
        {
            var uri    = new Uri("pack://application:,,,/favicon.ico", UriKind.Absolute);
            var stream = System.Windows.Application.GetResourceStream(uri)?.Stream;
            if (stream == null) return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    private static async Task SendHtml(HttpListenerResponse resp, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        resp.ContentType     = "text/html; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    /// <summary>Simple, read-only, shareable status page — no controls, safe to post in Discord.</summary>
    private string BuildStatusHtml(Models.GameServer srv)
    {
        var plugin   = Games.GameRegistry.Get(srv.GameId);
        var gameName = plugin?.GameName ?? srv.GameId;
        var isRunning = srv.Status == Models.ServerStatus.Running;
        var uptime   = isRunning ? (GetUptime?.Invoke(srv.Id) ?? "--:--:--") : null;
        var players  = isRunning ? (GetOnlinePlayers?.Invoke(srv.Id)?.ToList() ?? []) : [];
        string Esc(string s) => System.Net.WebUtility.HtmlEncode(s);

        var playerRows = players.Count > 0
            ? string.Join("", players.Select(p => $"<li>{Esc(p.Name)}</li>"))
            : "<li style=\"color:#8b949e\">No players online</li>";

        var showWakeButton = !isRunning && srv.WakeOnDemand;
        var wakeButtonHtml = showWakeButton ? BuildWakeButtonHtml(srv.Id) : "";

        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<link rel="icon" type="image/x-icon" href="/favicon.ico">
<title>{{Esc(srv.DisplayName)}} — Server Status</title>
<style>
body{font-family:-apple-system,Segoe UI,sans-serif;background:#0d1117;color:#c9d1d9;margin:0;padding:40px 16px;display:flex;justify-content:center}
.card{background:#161b22;border:1px solid #30363d;border-radius:10px;padding:28px 32px;max-width:420px;width:100%}
h1{font-size:20px;margin:0 0 4px;color:#f0f6fc}
.sub{color:#8b949e;font-size:13px;margin-bottom:18px}
.dot{display:inline-block;width:9px;height:9px;border-radius:50%;margin-right:6px;background:{{(isRunning ? "#3fb950" : "#6e7681")}}}
.stat{display:flex;justify-content:space-between;padding:8px 0;border-top:1px solid #21262d;font-size:14px}
ul{list-style:none;padding:0;margin:10px 0 0}
li{padding:4px 0;font-size:13px;color:#e6edf3}
.footer{margin-top:18px;font-size:11px;color:#6e7681;text-align:center}
.wake-btn{width:100%;margin-top:16px;background:#1f6feb;border:none;border-radius:6px;padding:10px;color:#fff;font-size:14px;font-weight:600;cursor:pointer}
.wake-btn:disabled{background:#30363d;color:#8b949e;cursor:default}
.wake-msg{margin-top:8px;font-size:12px;color:#8b949e;text-align:center;min-height:16px}
</style>
</head>
<body>
<div class="card">
  <h1><img src="/favicon.ico" alt="WGS" style="height:24px;vertical-align:middle;margin-right:8px;border-radius:4px"/>{{Esc(srv.DisplayName)}}</h1>
  <div class="sub">{{Esc(gameName)}}</div>
  <div class="stat"><span><span class="dot"></span>Status</span><span>{{(isRunning ? "Online" : "Offline")}}</span></div>
  {{(isRunning ? $"""<div class="stat"><span>Uptime</span><span>{uptime}</span></div>""" : "")}}
  <div class="stat"><span>Players</span><span>{{players.Count}}/{{srv.MaxPlayers}}</span></div>
  <ul>{{playerRows}}</ul>
  {{wakeButtonHtml}}
  <div class="footer">Powered by Windows Game Server</div>
</div>
</body>
</html>
""";
    }

    private static string BuildWakeButtonHtml(string serverId)
    {
        var escId = System.Net.WebUtility.HtmlEncode(serverId);
        return $$"""
  <button class="wake-btn" id="wakeBtn" onclick="wake()">Wake server</button>
  <div class="wake-msg" id="wakeMsg"></div>
  <script>
  function wake(){
    var btn=document.getElementById('wakeBtn'), msg=document.getElementById('wakeMsg');
    btn.disabled=true; btn.textContent='Starting...';
    fetch('/status/{{escId}}/wake',{method:'POST'})
      .then(function(r){return r.json().then(function(j){return {ok:r.ok,j:j};});})
      .then(function(res){
        if(res.ok){msg.textContent='Starting up — give it a minute, then connect normally.';}
        else{btn.disabled=false; btn.textContent='Wake server'; msg.textContent=res.j.error||'Could not start the server.';}
      })
      .catch(function(){btn.disabled=false; btn.textContent='Wake server'; msg.textContent='Request failed.';});
  }
  </script>
""";
    }

    private string BuildUiHtml() => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<link rel="icon" type="image/x-icon" href="/favicon.ico">
<title>WGS Dashboard</title>
<style>
*{box-sizing:border-box;margin:0;padding:0}
body{font-family:'Segoe UI',system-ui,sans-serif;background:#0d1117;color:#e6edf3;min-height:100vh}
/* Header */
.hdr{background:#161b22;border-bottom:1px solid #30363d;padding:12px 24px;display:flex;align-items:center;gap:12px;position:sticky;top:0;z-index:20}
.hdr-title{font-size:16px;font-weight:700;letter-spacing:-.3px}
.hdr-right{margin-left:auto;display:flex;align-items:center;gap:10px;font-size:12px;color:#8b949e}
.badge{border-radius:6px;padding:3px 10px;font-size:12px;border:1px solid #30363d;color:#8b949e;background:#21262d}
.badge.ok{border-color:#238636;color:#3fb950;background:#0d2116}
.badge.err{border-color:#da3633;color:#f85149;background:#2a0f0f}
/* Auth */
.auth-wrap{display:flex;align-items:center;justify-content:center;min-height:calc(100vh - 49px)}
.auth-card{background:#161b22;border:1px solid #30363d;border-radius:12px;padding:36px 40px;width:380px}
.auth-card h2{font-size:18px;margin-bottom:20px}
.field{margin-bottom:14px}
.field label{display:block;font-size:12px;color:#8b949e;margin-bottom:5px}
.field input{width:100%;background:#0d1117;border:1px solid #30363d;border-radius:6px;padding:9px 12px;color:#e6edf3;font-size:14px;outline:none;transition:border-color .15s}
.field input:focus{border-color:#58a6ff}
.btn-full{width:100%;background:#238636;border:none;border-radius:6px;padding:10px;color:#fff;cursor:pointer;font-size:14px;font-weight:600}
.btn-full:hover{background:#2ea043}
.ovl{position:fixed;inset:0;background:rgba(1,4,9,.75);display:flex;align-items:center;justify-content:center;z-index:60}
.ovl .auth-card{max-width:92vw}
.acct-qr{display:block;margin:10px auto;width:200px;height:200px;image-rendering:pixelated;background:#fff;border-radius:6px}
.acct-key{font-family:Consolas,monospace;font-size:13px;text-align:center;word-break:break-all;color:#e6edf3;margin-bottom:12px}
.acct-note{font-size:12px;color:#8b949e;margin-bottom:12px;line-height:1.5}
.btn-sec{width:100%;background:#21262d;border:1px solid #30363d;border-radius:6px;padding:9px;color:#e6edf3;cursor:pointer;font-size:13px;margin-top:8px}
.btn-sec:hover{background:#30363d}
/* Main layout */
.main{padding:20px 24px;max-width:1440px;margin:0 auto}
/* System bar */
.sysbar{display:grid;grid-template-columns:repeat(auto-fill,minmax(140px,1fr));gap:10px;margin-bottom:22px}
.sysc{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:14px 16px}
.sysc .lbl{font-size:10px;color:#8b949e;text-transform:uppercase;letter-spacing:.6px;margin-bottom:4px}
.sysc .val{font-size:20px;font-weight:700}
.sysc .sub{font-size:11px;color:#8b949e;margin-top:2px}
/* Section header */
.sec-hdr{display:flex;align-items:center;justify-content:space-between;margin-bottom:14px}
.sec-hdr h2{font-size:13px;font-weight:600;color:#8b949e;text-transform:uppercase;letter-spacing:.5px}
.sortsel{background:#161b22;color:#c9d1d9;border:1px solid #30363d;border-radius:6px;padding:5px 8px;font-size:12px;cursor:pointer}
/* Server grid */
.srv-grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(460px,1fr));gap:14px}
.srv{background:#161b22;border:1px solid #30363d;border-radius:10px;overflow:hidden;transition:border-color .15s}
.srv:hover{border-color:#58a6ff44}
/* Server card top */
.srv-top{padding:16px 16px 12px}
.srv-hdr{display:flex;align-items:flex-start;gap:10px}
.dot{width:9px;height:9px;border-radius:50%;margin-top:5px;flex-shrink:0;box-shadow:0 0 6px currentColor}
.dot.Running{color:#3fb950;background:#3fb950}
.dot.Stopped,.dot.NotInstalled{color:#8b949e;background:#8b949e}
.dot.Error{color:#f85149;background:#f85149}
.dot.Starting,.dot.Stopping,.dot.Installing,.dot.Updating{color:#58a6ff;background:#58a6ff}
.srv-name{font-weight:600;font-size:14px}
.srv-meta{font-size:11px;color:#8b949e;margin-top:2px}
.srv-uptime{font-size:11px;color:#3fb950;font-family:Consolas,monospace;margin-top:2px}
/* Stats row */
.srv-stats{display:flex;gap:16px;margin-top:10px;flex-wrap:wrap}
.stat{font-size:11px;color:#8b949e;display:flex;flex-direction:column;gap:2px}
.stat span{color:#e6edf3;font-weight:600;font-size:13px}
/* Mini perf sparkline */
.spark{width:100%;height:28px;margin-top:8px;display:none}
/* Player pills */
.players-row{margin-top:8px;display:flex;flex-wrap:wrap;gap:4px;min-height:0}
.player-pill{background:#21262d;border:1px solid #30363d;border-radius:4px;padding:2px 7px;font-size:11px;color:#c9d1d9}
.player-pill .ping{color:#8b949e;font-size:10px}
/* Action buttons */
.srv-btns{padding:10px 16px;display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:5px;border-top:1px solid #21262d}
.btn{border:none;border-radius:6px;padding:5px 4px;cursor:pointer;font-size:12px;font-weight:500;transition:opacity .15s;white-space:nowrap;text-align:center;min-width:0;overflow:hidden;text-overflow:ellipsis}
@media(max-width:500px){
  .srv-btns{grid-template-columns:repeat(3,minmax(0,1fr))}
}
.btn:disabled{opacity:.35;cursor:not-allowed}
.btn:hover:not(:disabled){opacity:.85}
.bg{background:#238636;color:#fff}
.br{background:#da3633;color:#fff}
.bb{background:#1f6feb;color:#fff}
.bo{background:#21262d;color:#e6edf3;border:1px solid #30363d}
/* Console row */
.con-row{padding:8px 16px 10px;display:flex;gap:6px;border-top:1px solid #21262d}
.con-row input{flex:1;background:#0d1117;border:1px solid #30363d;border-radius:6px;padding:5px 10px;color:#e6edf3;font-size:12px;font-family:Consolas,monospace;outline:none;transition:border-color .15s}
.con-row input:focus{border-color:#58a6ff}
/* Log panel */
.log-toggle{background:none;border:none;color:#8b949e;font-size:11px;cursor:pointer;padding:4px 16px 8px;display:block;width:100%;text-align:left}
.log-toggle:hover{color:#e6edf3}
.log-box{display:none;overflow-anchor:none;background:#0d1117;border-top:1px solid #21262d;padding:10px 14px;max-height:200px;overflow-y:auto;font-family:Consolas,monospace;font-size:11px;line-height:1.5}
.log-box.open{display:block}
.log-line{color:#8b949e;white-space:pre-wrap;word-break:break-all}
.log-line.System{color:#58a6ff}
.log-line.Warning{color:#d29922}
.log-line.Error{color:#f85149}
/* Backup row */
#bkrow_* div:last-child{border-bottom:none}
/* Toast */
.toast{position:fixed;bottom:20px;right:20px;background:#238636;color:#fff;padding:10px 18px;border-radius:8px;font-size:13px;opacity:0;transition:opacity .25s;pointer-events:none;z-index:99}
.toast.show{opacity:1}
.toast.err-t{background:#da3633}
/* Notes */
.notes-wrap{padding:6px 16px 10px;border-top:1px solid #21262d}
.notes-toggle{background:none;border:none;color:#8b949e;font-size:11px;cursor:pointer;padding:4px 16px 8px;display:block;width:100%;text-align:left}
.notes-toggle:hover{color:#e6edf3}
.notes-area{display:none;flex-direction:column;gap:5px}
.notes-area.open{display:flex}
.notes-area textarea{width:100%;background:#0d1117;border:1px solid #30363d;border-radius:6px;padding:7px 10px;color:#e6edf3;font-size:12px;font-family:'Segoe UI',system-ui,sans-serif;resize:vertical;min-height:64px;outline:none;transition:border-color .15s}
.notes-area textarea:focus{border-color:#58a6ff}
.notes-save{align-self:flex-end;background:#238636;border:none;border-radius:6px;padding:4px 14px;color:#fff;font-size:12px;cursor:pointer}
.notes-save:hover{background:#2ea043}
/* Scheduled tasks */
.sched-section{margin-top:22px}
.sched-list{display:flex;flex-direction:column;gap:8px}
.sched-item{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:12px 16px;display:flex;align-items:center;gap:10px;flex-wrap:wrap}
.sched-item .si-name{font-size:13px;font-weight:600;flex:1;min-width:120px}
.sched-item .si-meta{font-size:11px;color:#8b949e;display:flex;gap:14px;flex-wrap:wrap}
.sched-item .si-tag{background:#21262d;border:1px solid #30363d;border-radius:4px;padding:2px 8px;font-size:11px;color:#c9d1d9}
.sched-item .si-disabled{opacity:.45}
/* Player list panel */
.players-panel{padding:6px 16px 10px;border-top:1px solid #21262d;display:none}
.players-panel.open{display:block}
.players-toggle{background:none;border:none;color:#8b949e;font-size:11px;cursor:pointer;padding:4px 16px 8px;display:block;width:100%;text-align:left}
.players-toggle:hover{color:#e6edf3}
.player-row{display:flex;gap:8px;padding:4px 0;border-bottom:1px solid #21262d18;font-size:12px;align-items:center}
.player-row:last-child{border-bottom:none}
.player-row .pn{color:#e6edf3;flex:1}
.player-row .pp{color:#8b949e;font-size:11px;width:48px;text-align:right}
.player-row .pt{color:#8b949e;font-size:11px;width:64px;text-align:right}
/* Responsive */
@media(max-width:640px){
  .hdr{padding:10px 14px}
  .main{padding:12px 14px}
  .sysbar{grid-template-columns:repeat(2,1fr)}
  .srv-grid{grid-template-columns:1fr}
  .btn{font-size:11px}
  .sched-item{flex-direction:column;align-items:flex-start}
  .si-meta{flex-direction:column;gap:4px}
}
@media(max-width:360px){
  .sysbar{grid-template-columns:1fr 1fr}
  .hdr-title{font-size:14px}
}
</style>
</head>
<body>
<div class="hdr">
  <div class="hdr-title"><img src="/favicon.ico" alt="WGS" style="height:28px;vertical-align:middle;margin-right:8px"/>Dashboard</div>
  <div class="hdr-right">
    <span id="refreshTxt"></span>
    <span class="badge" id="conBadge">Connecting…</span>
    <a href="#" id="acctLink" onclick="openAccount();return false" style="font-size:11px;color:#8b949e;margin-left:10px">Account</a>
    <a href="#" onclick="logout();return false" style="font-size:11px;color:#8b949e;margin-left:10px">Log out</a>
  </div>
</div>

<!-- Auth screen -->
<div id="authWrap" class="auth-wrap">
  <div class="auth-card">
    <h2><img src="/favicon.ico" alt="WGS" style="height:32px;vertical-align:middle;margin-right:8px"/>Dashboard</h2>
    <div id="loginErr" style="display:none;color:#f85149;font-size:12px;margin-bottom:8px"></div>
    <div class="field"><label>Username</label>
      <input type="text" id="userInp" placeholder="Username" autocomplete="username"
             onkeydown="if(event.key==='Enter')document.getElementById('passInp').focus()">
    </div>
    <div class="field"><label>Password</label>
      <input type="password" id="passInp" placeholder="Password" autocomplete="current-password"
             onkeydown="if(event.key==='Enter')login()">
    </div>
    <div class="field" id="codeWrap" style="display:none"><label>Code from your authenticator app</label>
      <input type="text" id="codeInp" placeholder="123456" inputmode="numeric" autocomplete="one-time-code" maxlength="7"
             onkeydown="if(event.key==='Enter')login()">
    </div>
    <button class="btn-full" onclick="login()">Log in</button>
    <div style="text-align:center;margin-top:10px">
      <a href="#" style="font-size:11px;color:#8b949e" onclick="toggleTokenLogin();return false">Use an access token instead</a>
    </div>
    <div id="tokLoginWrap" style="display:none;margin-top:8px">
      <div class="field"><label>Access Token</label>
        <input type="password" id="tokInp" placeholder="Enter token…"
               onkeydown="if(event.key==='Enter')connect()">
      </div>
      <button class="btn-full" onclick="connect()">Connect</button>
    </div>
  </div>
</div>

<!-- App -->
<div id="appWrap" style="display:none">
  <div class="main">
    <!-- System metrics -->
    <div class="sysbar">
      <div class="sysc"><div class="lbl">CPU</div><div class="val" id="sCpu">—</div></div>
      <div class="sysc"><div class="lbl">Memory</div><div class="val" id="sMem">—</div><div class="sub" id="sMemSub"></div></div>
      <div class="sysc"><div class="lbl">Running</div><div class="val" id="sRun">—</div><div class="sub" id="sTotal"></div></div>
      <div class="sysc"><div class="lbl">BW ↓</div><div class="val" id="sNetIn">—</div></div>
      <div class="sysc"><div class="lbl">BW ↑</div><div class="val" id="sNetOut">—</div></div>
    </div>
    <!-- Servers -->
    <div class="sec-hdr">
      <h2>Servers</h2>
      <select class="sortsel" id="sortSel" onchange="setSortMode(this.value)">
        <option value="name-asc">A → Z</option>
        <option value="name-desc">Z → A</option>
        <option value="game-asc">Game</option>
        <option value="status">Status</option>
      </select>
    </div>
    <div class="srv-grid" id="srvGrid"></div>

    <!-- Scheduled tasks -->
    <div class="sched-section" id="schedSection" style="display:none">
      <div class="sec-hdr" style="margin-top:10px">
        <h2>Scheduled Tasks</h2>
      </div>
      <div class="sched-list" id="schedList"></div>
    </div>
  </div>
</div>

<div class="toast" id="toast"></div>

<!-- Account: two-factor sign-in -->
<div id="acctOvl" class="ovl" style="display:none" onclick="if(event.target===this)closeAccount()">
  <div class="auth-card">
    <h2>Account <span id="acctUser" style="color:#8b949e;font-weight:400"></span></h2>
    <div id="acctErr" style="display:none;color:#f85149;font-size:12px;margin-bottom:8px"></div>
    <div id="acctBody"></div>
    <button class="btn-sec" onclick="closeAccount()">Close</button>
  </div>
</div>

<script>
let TOKEN='', refreshIv=null, logOffsets={}, logOpen={};

// ── Auth ──────────────────────────────────────────────────────────────────
function connect(){
  const t=(document.getElementById('tokInp').value||'').trim();
  // Full reload, not loadAll() in place — guarantees no stale server cards survive from whoever
  // was logged in before (their button set may differ, e.g. restricted vs unrestricted).
  if(t){localStorage.setItem('wgs_token',t);location.reload();}
}
function toggleTokenLogin(){
  const w=document.getElementById('tokLoginWrap');
  w.style.display=w.style.display==='none'?'':'none';
}
async function login(){
  const errEl=document.getElementById('loginErr');
  errEl.style.display='none';
  const username=(document.getElementById('userInp').value||'').trim();
  const password=document.getElementById('passInp').value||'';
  const code=(document.getElementById('codeInp').value||'').trim();
  if(!username||!password)return;
  try{
    const r=await fetch('/api/login',{method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({username,password,code})});
    let data={};try{data=await r.json();}catch(e){}
    if(!r.ok){
      if(data.needCode){
        document.getElementById('codeWrap').style.display='';
        const ci=document.getElementById('codeInp');
        if(code){ci.value='';errEl.textContent=data.error||'Wrong code';errEl.style.display='';}
        ci.focus();
        return;
      }
      errEl.textContent=data.error||'Invalid username or password';errEl.style.display='';return;
    }
    localStorage.setItem('wgs_token',data.token);
    location.reload(); // guarantees no stale cards from a previous session's user/permissions
  }catch(e){errEl.textContent='Could not reach the server';errEl.style.display='';}
}

// ── Account (two-factor sign-in) ───────────────────────────────────────────
function acctErr(msg){const e=document.getElementById('acctErr');e.textContent=msg||'';e.style.display=msg?'':'none';}
async function acctPost(path,body){
  const r=await fetch('/api/account/'+path,{method:'POST',
    headers:{'Authorization':'Bearer '+TOKEN,'Content-Type':'application/json'},body:JSON.stringify(body)});
  let d={};try{d=await r.json();}catch(e){}
  if(!r.ok)throw new Error(d.error||('Error '+r.status));
  return d;
}
async function openAccount(){
  acctErr('');
  document.getElementById('acctOvl').style.display='';
  const body=document.getElementById('acctBody');
  body.innerHTML='<div class="acct-note">Loading…</div>';
  let info;
  try{info=await api('account/info');}
  catch(e){body.innerHTML='<div class="acct-note">Two-factor sign-in is set per user account. You are connected with an access token, which has no account to change.</div>';return;}
  document.getElementById('acctUser').textContent='· '+info.username;
  if(info.twoFactor){
    body.innerHTML='<div class="acct-note">Two-factor sign-in is <b style="color:#3fb950">on</b>. Signing in asks for a code from your authenticator app.</div>'
      +'<div class="field"><label>Password</label><input type="password" id="acPw" autocomplete="current-password"></div>'
      +'<div class="field"><label>Current code</label><input type="text" id="acCode" inputmode="numeric" autocomplete="one-time-code" maxlength="7"></div>'
      +'<button class="btn-full" style="background:#da3633" onclick="disable2fa()">Turn off two-factor sign-in</button>';
  }else{
    body.innerHTML='<div class="acct-note">Two-factor sign-in is <b>off</b>. Turn it on and signing in also asks for a 6-digit code from an authenticator app on your phone (Google Authenticator, Microsoft Authenticator, 2FAS, Authy …).</div>'
      +'<div class="field"><label>Password</label><input type="password" id="acPw" autocomplete="current-password" onkeydown="if(event.key===\'Enter\')begin2fa()"></div>'
      +'<button class="btn-full" onclick="begin2fa()">Set up two-factor sign-in</button>';
  }
}
function closeAccount(){document.getElementById('acctOvl').style.display='none';}
async function begin2fa(){
  acctErr('');
  try{
    const d=await acctPost('2fa/begin',{password:document.getElementById('acPw').value||''});
    document.getElementById('acctBody').innerHTML=
      '<div class="acct-note">1. Scan this with your authenticator app, or enter the key by hand.</div>'
      +'<img class="acct-qr" alt="QR code" src="'+esc(d.qr)+'">'
      +'<div class="acct-key">'+esc(d.secret)+'</div>'
      +'<div class="acct-note">2. Type the 6-digit code the app shows.</div>'
      +'<div class="field"><input type="text" id="acCode" inputmode="numeric" autocomplete="one-time-code" maxlength="7" placeholder="123456" onkeydown="if(event.key===\'Enter\')enable2fa()"></div>'
      +'<button class="btn-full" onclick="enable2fa()">Turn on</button>'
      +'<div class="acct-note" style="margin-top:10px">If you lose the phone, an admin can turn two-factor sign-in off for you in WGS → Settings → Users.</div>';
    document.getElementById('acCode').focus();
  }catch(e){acctErr(e.message);}
}
async function enable2fa(){
  acctErr('');
  try{await acctPost('2fa/enable',{code:document.getElementById('acCode').value||''});toast('Two-factor sign-in is on');openAccount();}
  catch(e){acctErr(e.message);}
}
async function disable2fa(){
  acctErr('');
  try{
    await acctPost('2fa/disable',{password:document.getElementById('acPw').value||'',code:document.getElementById('acCode').value||''});
    toast('Two-factor sign-in is off');openAccount();
  }catch(e){acctErr(e.message);}
}
function logout(){
  TOKEN='';
  RESTRICTED=null;
  localStorage.removeItem('wgs_token');
  if(refreshIv){clearInterval(refreshIv);refreshIv=null;}
  document.getElementById('userInp').value='';
  document.getElementById('passInp').value='';
  document.getElementById('codeInp').value='';
  document.getElementById('codeWrap').style.display='none';
  closeAccount();
  document.getElementById('appWrap').style.display='none';
  document.getElementById('authWrap').style.display='';
}
(function(){
  const t=localStorage.getItem('wgs_token');
  if(t){TOKEN=t;document.getElementById('tokInp').value=t;}
})();

// ── API ───────────────────────────────────────────────────────────────────
async function api(path,method,body){
  const r=await fetch('/api/'+path,{
    method:method||'GET',
    headers:{'Authorization':'Bearer '+TOKEN,'Content-Type':'application/json'},
    body:body?JSON.stringify(body):null
  });
  if(!r.ok)throw r.status;
  return r.json();
}

// ── Main refresh ─────────────────────────────────────────────────────────
let RESTRICTED=null; // null = not yet known; resolved once per session from /api/me
async function loadAll(){
  try{
    if(RESTRICTED===null){
      try{const me=await api('me');RESTRICTED=!!me.restricted;}catch(e){RESTRICTED=false;}
    }
    const[sv,sys]=await Promise.all([api('servers'),api('system')]);
    loadScheduled();
    document.getElementById('conBadge').textContent='Connected';
    document.getElementById('conBadge').className='badge ok';
    document.getElementById('authWrap').style.display='none';
    document.getElementById('appWrap').style.display='';
    const sortSel=document.getElementById('sortSel');
    if(sortSel&&sortSel.value!==sortMode)sortSel.value=sortMode;
    renderSys(sys,sv);
    renderServers(sv);
    document.getElementById('refreshTxt').textContent='Updated '+new Date().toLocaleTimeString('en');
    if(!refreshIv)refreshIv=setInterval(loadAll,5000);
  }catch(e){
    // A token that no longer works (new token made in WGS, user disabled or deleted): go back to
    // the sign-in page instead of polling with it every 5 seconds.
    if(e===401&&TOKEN){logout();return;}
    document.getElementById('conBadge').textContent='No connection';
    document.getElementById('conBadge').className='badge err';
  }
}

// ── System bar ───────────────────────────────────────────────────────────
function fmtNet(v){if(v==null)return'—';return v<1024?v.toFixed(0)+' KB/s':(v/1024).toFixed(1)+' MB/s';}
function renderSys(s,sv){
  document.getElementById('sCpu').textContent  =s.CpuPercent!=null?s.CpuPercent.toFixed(1)+'%':'—';
  document.getElementById('sMem').textContent  =s.MemUsedGb!=null?s.MemUsedGb.toFixed(1)+' GB':'—';
  document.getElementById('sMemSub').textContent=s.MemTotalGb?'/ '+s.MemTotalGb.toFixed(1)+' GB':'';
  const run=sv.filter(x=>x.Status==='Running').length;
  document.getElementById('sRun').textContent   =run;
  document.getElementById('sTotal').textContent ='/ '+sv.length+' total';
  document.getElementById('sNetIn').textContent =fmtNet(s.NetworkInKbs);
  document.getElementById('sNetOut').textContent=fmtNet(s.NetworkOutKbs);
}

// ── Server cards ──────────────────────────────────────────────────────────
function sc(s){return{Running:'Running',Stopped:'Stopped',NotInstalled:'Stopped',
  Error:'Error',Starting:'Starting',Stopping:'Stopping',
  Installing:'Installing',Updating:'Updating'}[s]||'Stopped';}
function esc(s){return(s||'').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');}
function statusLabel(s){return{Running:'Running',Stopped:'Stopped',NotInstalled:'Not installed',
  Error:'Error',Starting:'Starting…',Stopping:'Stopping…',
  Installing:'Installing…',Updating:'Updating…'}[s]||s;}

let sortMode=localStorage.getItem('wgsSortMode')||'name-asc';
function setSortMode(v){sortMode=v;localStorage.setItem('wgsSortMode',v);if(lastServerList)renderServers(lastServerList);}

const statusOrder={Running:0,Starting:1,Updating:1,Installing:1,Stopping:2,Stopped:3,Error:4,NotInstalled:5};
function sortServers(list){
  const arr=[...list];
  switch(sortMode){
    case 'name-desc': arr.sort((a,b)=>b.DisplayName.localeCompare(a.DisplayName)); break;
    case 'game-asc':  arr.sort((a,b)=>a.GameId.localeCompare(b.GameId)); break;
    case 'status':    arr.sort((a,b)=>(statusOrder[a.Status]??9)-(statusOrder[b.Status]??9)); break;
    default:          arr.sort((a,b)=>a.DisplayName.localeCompare(b.DisplayName));
  }
  return arr;
}

let lastServerList=null;
function renderServers(list){
  lastServerList=list;
  const sorted=sortServers(list);
  const grid=document.getElementById('srvGrid');
  const existing=new Set([...grid.querySelectorAll('.srv')].map(el=>el.dataset.id));
  const incoming=new Set(sorted.map(s=>s.Id));
  // Remove stale cards
  existing.forEach(id=>{if(!incoming.has(id))document.querySelector('.srv[data-id="'+id+'"]')?.remove();});
  sorted.forEach(s=>upsertCard(s));
  // Reorder DOM to match sort order. Only touch a card that is actually out of place: moving a node in the DOM resets
  // the scroll position of everything inside it, which threw an open console log back to the top every 5 seconds.
  let prev=null;
  sorted.forEach(s=>{
    const card=grid.querySelector('.srv[data-id="'+s.Id+'"]');
    if(!card)return;
    const expected=prev?prev.nextElementSibling:grid.firstElementChild;
    if(card!==expected){
      const lb=card.querySelector('.log-box'),st=lb?lb.scrollTop:0;
      grid.insertBefore(card,expected);
      if(lb)lb.scrollTop=st;
    }
    prev=card;
  });
}

function upsertCard(s){
  const grid=document.getElementById('srvGrid');
  let card=grid.querySelector('.srv[data-id="'+s.Id+'"]');
  const isNew=!card;

  const isRun=s.Status==='Running',isStop=!isRun&&s.Status!=='Starting'&&s.Status!=='Stopping';
  const isBusy=s.Status==='Starting'||s.Status==='Stopping'||s.Status==='Installing'||s.Status==='Updating';

  if(isNew){
    card=document.createElement('div');card.className='srv';card.dataset.id=s.Id;
    card.innerHTML=`
<div class="srv-top">
  <div class="srv-hdr">
    <div class="dot" id="dot_${s.Id}"></div>
    <div style="flex:1">
      <div class="srv-name">${esc(s.DisplayName)}</div>
      <div class="srv-meta" id="meta_${s.Id}"></div>
      <div class="srv-uptime" id="up_${s.Id}" style="display:none"></div>
    </div>
  </div>
  <div class="srv-stats">
    <div class="stat"><span id="pl_${s.Id}">${s.CurrentPlayers}/${s.MaxPlayers}</span>Players</div>
    <div class="stat"><span>${s.ServerPort}</span>Port</div>
    <div class="stat" id="tkst_${s.Id}" style="display:none"><span id="tk_${s.Id}"></span>Tick</div>
  </div>
  <svg class="spark" id="spark_${s.Id}" viewBox="0 0 100 28" preserveAspectRatio="none"></svg>
  <div class="players-row" id="plrow_${s.Id}"></div>
</div>
<div class="srv-btns">
  <button class="btn bg" id="btn_start_${s.Id}" onclick="act('${s.Id}','start')">▶ Start</button>
  <button class="btn br" id="btn_stop_${s.Id}"  onclick="act('${s.Id}','stop')">■ Stop</button>
  <button class="btn bb" id="btn_restart_${s.Id}" onclick="act('${s.Id}','restart')">↺ Restart</button>
  ${RESTRICTED?'':`
  <button class="btn bo" onclick="act('${s.Id}','update')">⬇ Update</button>
  <button class="btn bo" onclick="act('${s.Id}','backup')">💾 Backup</button>
  <button class="btn bo" onclick="toggleBackups('${s.Id}')">📂 Backups</button>
  `}
</div>
<div id="bkrow_${s.Id}" style="display:none;padding:6px 16px;border-top:1px solid #21262d"></div>
<button class="players-toggle" id="pltog_${s.Id}" onclick="togglePlayers('${s.Id}')">▼ Players (0)</button>
<div class="players-panel" id="plpanel_${s.Id}"></div>
<div class="con-row">
  <input id="c_${s.Id}" placeholder="Console command…">
  <button class="btn bo" onclick="sendCmd('${s.Id}')">Send</button>
</div>
<div style="display:flex;align-items:center;border-top:1px solid #21262d">
  <button class="log-toggle" style="padding:4px 16px 8px;flex:1;text-align:left;border-top:none" onclick="toggleLog('${s.Id}')">▼ Console Log</button>
  <button onclick="downloadLog('${s.Id}')" style="background:none;border:none;color:#8b949e;font-size:11px;cursor:pointer;padding:4px 16px 8px" title="Download full log">⬇ Download</button>
</div>
<div class="log-box" id="log_${s.Id}"></div>
<button class="notes-toggle" onclick="toggleNotes('${s.Id}')">📝 Notes</button>
<div class="notes-wrap" style="padding-top:0">
  <div class="notes-area" id="notes_${s.Id}">
    <textarea id="ntxt_${s.Id}" placeholder="Server notes…" rows="3"></textarea>
    <button class="notes-save" onclick="saveNotes('${s.Id}')">Save</button>
  </div>
</div>
`;
    grid.appendChild(card);
  }

  // Update only dynamic fields — never rebuild the whole card
  const dot=document.getElementById('dot_'+s.Id);
  if(dot){dot.className='dot '+sc(s.Status);}
  const meta=document.getElementById('meta_'+s.Id);
  if(meta)meta.textContent=s.GameId+' · '+statusLabel(s.Status);
  const upEl=document.getElementById('up_'+s.Id);
  if(upEl)upEl.style.display=isRun?'block':'none';
  const btnStart=document.getElementById('btn_start_'+s.Id);
  if(btnStart)btnStart.disabled=isRun||isBusy;
  const btnStop=document.getElementById('btn_stop_'+s.Id);
  if(btnStop)btnStop.disabled=isStop;
  const btnRestart=document.getElementById('btn_restart_'+s.Id);
  if(btnRestart)btnRestart.disabled=!isRun;

  // Players toggle — only useful when running
  const pltogEl=document.getElementById('pltog_'+s.Id);
  if(pltogEl)pltogEl.style.display=isRun?'block':'none';
  if(!isRun){const pp=document.getElementById('plpanel_'+s.Id);if(pp)pp.classList.remove('open');}
  if(isRun){fetchDetail(s.Id);fetchPerf(s.Id);fetchTick(s.Id);}
  else{
    const tk=document.getElementById('tkst_'+s.Id);if(tk)tk.style.display='none';
    delete _tickAt[s.Id];
    const sp=document.getElementById('spark_'+s.Id);if(sp)sp.style.display='none';
    // Load notes for stopped servers once
    if(_serverNotes[s.Id]==null&&s.Notes!=null){
      _serverNotes[s.Id]=s.Notes;
      const ntxt=document.getElementById('ntxt_'+s.Id);
      if(ntxt)ntxt.value=s.Notes;
    }
  }
  if(isNew&&logOpen[s.Id])openLog(s.Id);
}

// ── Tick rate (games with a web API or a stats line in their log) — every 30 s, not every refresh ──
const _tickAt={};
async function fetchTick(id){
  const now=Date.now();
  if(_tickAt[id]&&now-_tickAt[id]<30000)return;
  _tickAt[id]=now;
  try{
    const r=await api('servers/'+id+'/tickrate');
    const box=document.getElementById('tkst_'+id),el=document.getElementById('tk_'+id);
    if(!box||!el)return;
    if(!r||r.Value==null||r.Value<=0){box.style.display='none';return;}
    el.textContent=r.Text;
    el.style.color=r.Health==='ok'?'#3fb950':r.Health==='low'?'#d29922':r.Health==='bad'?'#f85149':'';
    box.title='How fast the server simulates the game'+(r.Target?' (target '+r.Target+')':'')+(r.Detail?' - '+r.Detail:'');
    box.style.display='flex';
  }catch(e){}
}

// ── Server detail (uptime + players) ─────────────────────────────────────
const _serverNotes={};
async function fetchDetail(id){
  try{
    const d=await api('servers/'+id);
    const el=document.getElementById('up_'+id);
    if(el){el.textContent='Uptime: '+d.Uptime;el.style.display='block';}
    const plEl=document.getElementById('pl_'+id);
    if(plEl)plEl.textContent=d.Players.length+'/'+d.MaxPlayers;
    // Old pills row (hidden, kept for compat)
    const row=document.getElementById('plrow_'+id);
    if(row)row.innerHTML='';
    // Player toggle label
    const pltog=document.getElementById('pltog_'+id);
    if(pltog)pltog.textContent=(d.Players.length>0?'▼':'▼')+' Players ('+d.Players.length+')';
    // Player panel (if open)
    const plpanel=document.getElementById('plpanel_'+id);
    if(plpanel&&plpanel.classList.contains('open'))renderPlayerPanel(id,d.Players,d.MaxPlayers);
    // Notes — init once
    const ntxt=document.getElementById('ntxt_'+id);
    if(ntxt&&_serverNotes[id]==null){_serverNotes[id]=d.Notes||'';ntxt.value=_serverNotes[id];}
  }catch(e){}
}

function renderPlayerPanel(id,players,maxPlayers){
  const plpanel=document.getElementById('plpanel_'+id);
  if(!plpanel)return;
  if(players.length===0){plpanel.innerHTML='<div style="font-size:12px;color:#8b949e;padding:2px 0">No players online.</div>';return;}
  plpanel.innerHTML='<div class="player-row" style="font-size:10px;color:#8b949e;font-weight:600"><span class="pn">Name</span><span class="pp">Ping</span><span class="pt">Connected</span></div>'+
    players.map(p=>`<div class="player-row"><span class="pn">${esc(p.Name)}</span><span class="pp">${p.Ping>0?p.Ping+'ms':'—'}</span><span class="pt">${p.ConnectedText||'—'}</span></div>`).join('');
}

function togglePlayers(id){
  const panel=document.getElementById('plpanel_'+id);
  const tog=document.getElementById('pltog_'+id);
  if(!panel)return;
  if(panel.classList.contains('open')){panel.classList.remove('open');return;}
  panel.classList.add('open');
  // Refresh immediately
  api('servers/'+id).then(d=>{
    const pltog=document.getElementById('pltog_'+id);
    if(pltog)pltog.textContent='▼ Players ('+d.Players.length+')';
    renderPlayerPanel(id,d.Players,d.MaxPlayers);
  }).catch(()=>{});
}

// ── Log download ──────────────────────────────────────────────────────────
async function downloadLog(id){
  try{
    const r=await fetch('/api/servers/'+id+'/log/download',{
      headers:{'Authorization':'Bearer '+TOKEN}
    });
    if(!r.ok){toast('Download failed: '+r.status,true);return;}
    const text=await r.text();
    const blob=new Blob([text],{type:'text/plain'});
    const url=URL.createObjectURL(blob);
    const a=document.createElement('a');
    a.href=url;a.download=id+'_console.log';
    document.body.appendChild(a);a.click();
    setTimeout(()=>{URL.revokeObjectURL(url);a.remove();},1000);
  }catch(e){toast('Download failed',true);}
}

// ── Notes ─────────────────────────────────────────────────────────────────
function toggleNotes(id){
  const area=document.getElementById('notes_'+id);
  if(!area)return;
  area.classList.toggle('open');
}
async function saveNotes(id){
  const ntxt=document.getElementById('ntxt_'+id);
  if(!ntxt)return;
  try{
    await api('servers/'+id+'/notes','PATCH',{notes:ntxt.value});
    _serverNotes[id]=ntxt.value;
    toast('Notes saved');
  }catch(e){toast('Save failed',true);}
}

// ── Scheduled tasks ───────────────────────────────────────────────────────
async function loadScheduled(){
  try{
    const tasks=await api('scheduled-tasks');
    const sec=document.getElementById('schedSection');
    const list=document.getElementById('schedList');
    if(!tasks||tasks.length===0){if(sec)sec.style.display='none';return;}
    if(sec)sec.style.display='';
    list.innerHTML=tasks.map(t=>`
<div class="sched-item${t.IsEnabled?'':' si-disabled'}">
  <div class="si-name">${esc(t.serverName)} — ${esc(t.action)}</div>
  <div class="si-meta">
    <span>${esc(t.frequency)}</span>
    ${t.lastRun?`<span>Last: ${esc(t.lastRun)}</span>`:''}
    ${t.nextRun?`<span>Next: ${esc(t.nextRun)}</span>`:''}
    ${!t.IsEnabled?'<span style="color:#f85149">Disabled</span>':''}
  </div>
  <button class="btn bo" style="white-space:nowrap" onclick="runTask('${t.Id}')">▶ Run now</button>
</div>`).join('');
  }catch(e){}
}
async function runTask(id){
  if(!confirm('Run this scheduled task now?'))return;
  try{await api('scheduled-tasks/'+id+'/run','POST');toast('Task triggered');}
  catch(e){toast('Failed: '+e,true);}
}

// ── Mini CPU sparkline ────────────────────────────────────────────────────
async function fetchPerf(id){
  try{
    const samples=await api('servers/'+id+'/perf?minutes=5');
    const sp=document.getElementById('spark_'+id);
    if(!sp)return;
    if(!samples||samples.length<2){sp.style.display='none';return;}
    sp.style.display='block';
    const w=100,h=28,n=samples.length;
    const pts=samples.map((s,i)=>{
      const x=n>1?(i/(n-1))*w:0;
      const y=h-(Math.max(0,Math.min(100,s.cpu))/100)*h;
      return x.toFixed(1)+','+y.toFixed(1);
    }).join(' ');
    sp.innerHTML=`<polyline points="${pts}" fill="none" stroke="#58a6ff" stroke-width="1.5" vector-effect="non-scaling-stroke"/>`;
  }catch(e){}
}

// ── Log viewer ────────────────────────────────────────────────────────────
function toggleLog(id){
  const box=document.getElementById('log_'+id);
  if(!box)return;
  if(box.classList.contains('open')){box.classList.remove('open');logOpen[id]=false;}
  else{openLog(id);}
}
function openLog(id){
  const box=document.getElementById('log_'+id);
  if(!box)return;
  box.classList.add('open');
  logOpen[id]=true;
  pollLog(id);
}
async function pollLog(id){
  const box=document.getElementById('log_'+id);
  if(!box||!box.classList.contains('open'))return;
  try{
    const offset=logOffsets[id]||0;
    const r=await api('servers/'+id+'/log?offset='+offset);
    if(r.lines&&r.lines.length>0){
      // Follow the output only if the reader is already at the bottom; otherwise leave the view where they put it.
      const atBottom=box.scrollHeight-box.scrollTop-box.clientHeight<30;
      r.lines.forEach((line,i)=>{
        const div=document.createElement('div');
        div.className='log-line '+(r.types[i]||'');
        div.textContent=line;
        box.appendChild(div);
      });
      // Keep max 300 lines (trimming from the top shifts the content up, so compensate when not following)
      const heightBefore=box.scrollHeight;
      while(box.children.length>300)box.removeChild(box.firstChild);
      if(atBottom)box.scrollTop=box.scrollHeight;
      else box.scrollTop=Math.max(0,box.scrollTop-(heightBefore-box.scrollHeight));
    }
    logOffsets[id]=r.nextOffset;
  }catch(e){}
  setTimeout(()=>pollLog(id),2000);
}

// ── Backup list ───────────────────────────────────────────────────────────
async function toggleBackups(id){
  const row=document.getElementById('bkrow_'+id);
  if(!row)return;
  if(row.style.display!=='none'){row.style.display='none';return;}
  row.style.display='';
  row.innerHTML='<span style="font-size:12px;color:#8b949e">Loading…</span>';
  try{
    const list=await api('servers/'+id+'/backups');
    if(!list||list.length===0){row.innerHTML='<span style="font-size:12px;color:#8b949e">No backups found.</span>';return;}
    row.innerHTML=list.map(b=>`
<div style="display:flex;align-items:center;gap:8px;padding:3px 0;border-bottom:1px solid #21262d26">
  <span style="font-size:11px;color:#c9d1d9;flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${esc(b.fileName)}">${esc(b.fileName)}</span>
  <span style="font-size:11px;color:#8b949e;white-space:nowrap">${esc(b.sizeText)}</span>
  <span style="font-size:11px;color:#8b949e;white-space:nowrap">${esc(b.createdAt)}</span>
  <button class="btn bo" style="padding:2px 8px;font-size:11px" onclick="restoreBackup('${id}','${esc(b.fileName)}')">Restore</button>
</div>`).join('');
  }catch(e){row.innerHTML='<span style="font-size:12px;color:#f85149">Error loading backups</span>';}
}
async function restoreBackup(id,fileName){
  if(!confirm('Restore backup "'+fileName+'"? This will overwrite current server files.'))return;
  try{await api('servers/'+id+'/restore','POST',{fileName});toast('Restore started');}
  catch(e){toast('Restore failed: '+e,true);}
}

// ── Actions ───────────────────────────────────────────────────────────────
async function act(id,a){
  try{await api('servers/'+id+'/'+a,'POST');toast(a);setTimeout(loadAll,1500);}
  catch(e){toast('Error: '+e,true);}
}
async function sendCmd(id){
  const el=document.getElementById('c_'+id);
  if(!el||!el.value.trim())return;
  try{await api('servers/'+id+'/cmd','POST',{command:el.value});el.value='';toast('Sent');}
  catch(e){toast('Error',true);}
}

// ── Toast ─────────────────────────────────────────────────────────────────
function toast(msg,err){
  const t=document.getElementById('toast');
  t.textContent=msg;
  t.className='toast'+(err?' err-t':'')+' show';
  clearTimeout(t._tid);
  t._tid=setTimeout(()=>{t.className='toast'+(err?' err-t':'');},2500);
}

// ── Boot ──────────────────────────────────────────────────────────────────
if(TOKEN)loadAll();
</script>
</body>
</html>
""";

    public void Dispose() => Stop();
}
